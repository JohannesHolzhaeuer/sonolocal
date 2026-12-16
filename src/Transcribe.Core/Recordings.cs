using System.Globalization;

namespace Transcribe.Core;

/// <summary>
/// The local recordings directory layout and the queries that read it.
///
/// One subdirectory per recording; the transcript and the summary live next to
/// the audio:
///
///   &lt;recordingsDir&gt;/&lt;id&gt;/&lt;id&gt;.wav       audio as delivered by its source
///   &lt;recordingsDir&gt;/&lt;id&gt;/&lt;id&gt;.flac      imported audio (converted with ffmpeg)
///   &lt;recordingsDir&gt;/&lt;id&gt;/&lt;id&gt;.&lt;ext&gt;     audio in whatever format the source stored
///   &lt;recordingsDir&gt;/&lt;id&gt;/transcript.txt whisper output
///   &lt;recordingsDir&gt;/&lt;id&gt;/summary.md     llama output (rendered from the card when present)
///   &lt;recordingsDir&gt;/&lt;id&gt;/summary.json   the structured summary card (HTML/image source)
///   &lt;recordingsDir&gt;/&lt;id&gt;/summary.png    the card rendered as an image
/// </summary>
public static class Recordings
{
    /// <summary>Audio file names (lowercase, with dot) whisper's built-in decoder understands.</summary>
    public static readonly IReadOnlyList<string> AudioExtensions =
        [".wav", ".flac", ".mp3", ".m4a", ".aac", ".ogg", ".opus", ".aiff"];

    /// <summary>True when the file name ends in one of the supported audio extensions (case-insensitive).</summary>
    public static bool IsAudioFile(string path) =>
        AudioExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    /// <summary>
    /// The audio files directly inside <paramref name="directory"/> (not
    /// recursive), sorted by name; empty when the directory does not exist.
    /// </summary>
    public static IReadOnlyList<string> ListAudioFiles(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return [];
        }

        return Directory.EnumerateFiles(directory)
            .Where(IsAudioFile)
            .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>The recording's subdirectory (<c>&lt;recordingsDir&gt;/&lt;id&gt;</c>).</summary>
    public static string RecordingDir(string recordingsDir, string recordingId) =>
        Path.Combine(recordingsDir, recordingId);

    /// <summary>
    /// Throws when <paramref name="recordingId"/> is not a plain directory
    /// name: recording ids are plain names, anything else would escape the
    /// recordings directory.
    /// </summary>
    public static void EnsurePlainId(string recordingId)
    {
        if (string.IsNullOrEmpty(recordingId)
            || recordingId is "." or ".."
            || Path.GetFileName(recordingId) != recordingId)
        {
            throw new ArgumentException("recording id must be a plain directory name", nameof(recordingId));
        }
    }

    /// <summary>Path of the recording's plain WAV audio.</summary>
    public static string AudioPath(string recordingsDir, string recordingId) =>
        Path.Combine(RecordingDir(recordingsDir, recordingId), $"{recordingId}.wav");

    /// <summary>
    /// Path of the enhanced (improved) copy of the recording's audio, written
    /// by the optional preprocessing step (see <c>Ffmpeg.Enhance</c>).
    /// <see cref="FindAudio"/> never matches it (it only looks for
    /// <c>&lt;id&gt;&lt;ext&gt;</c>), so the original stays the recording's
    /// audio and the enhanced file is purely an intermediate.
    /// </summary>
    public static string EnhancedAudioPath(string recordingsDir, string recordingId) =>
        Path.Combine(RecordingDir(recordingsDir, recordingId), $"{recordingId}.enhanced.flac");

    /// <summary>
    /// The recording's audio file, whatever its source: pulled audio delivers
    /// <c>&lt;id&gt;.wav</c>, imports <c>&lt;id&gt;.flac</c>, downloads keep the
    /// format the source stored (usually <c>.flac</c>). <see langword="null"/>
    /// when no audio is present.
    /// </summary>
    public static string? FindAudio(string recordingsDir, string recordingId)
    {
        var dir = RecordingDir(recordingsDir, recordingId);
        foreach (var ext in AudioExtensions)
        {
            var candidate = Path.Combine(dir, recordingId + ext);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>True when at least one audio file of the recording is in its subdirectory.</summary>
    public static bool IsDownloaded(string recordingsDir, string recordingId) =>
        FindAudio(recordingsDir, recordingId) is not null;

    /// <summary>
    /// The length of an audio file in seconds from its header: the total
    /// samples over the sample rate of a FLAC file (its STREAMINFO block, the
    /// first metadata block) or the <c>data</c> chunk size over the byte rate
    /// of a RIFF/WAVE file. <see langword="null"/> for anything else, an
    /// unreadable file or a zero rate.
    /// </summary>
    public static double? AudioSeconds(string audioPath)
    {
        try
        {
            using var stream = File.OpenRead(audioPath);
            Span<byte> header = stackalloc byte[12];
            if (stream.Read(header) < 8)
            {
                return null;
            }

            if (header[..4].SequenceEqual("fLaC"u8))
            {
                return FlacSeconds(stream, header[4..8]);
            }

            return header[..4].SequenceEqual("RIFF"u8) && header[8..] is [(byte)'W', (byte)'A', (byte)'V', (byte)'E']
                ? WavSeconds(stream)
                : null;
        }
        catch (Exception)
        {
            return null; // unreadable: unknown
        }
    }

    /// <summary>
    /// The length from the FLAC STREAMINFO block whose four header bytes
    /// (<paramref name="blockHeader"/>: the last-block flag, the block type
    /// and the 24-bit length) were read already, as were the first 4 of its
    /// 10 size bytes (block sizes, frame sizes) with the 12-byte file header:
    /// the 6 size bytes left precede the 8 bytes holding the 20-bit sample
    /// rate and the 36-bit total sample count (big-endian).
    /// </summary>
    private static double? FlacSeconds(Stream stream, ReadOnlySpan<byte> blockHeader)
    {
        if ((blockHeader[0] & 0x7F) != 0)
        {
            return null; // not the STREAMINFO block (type 0)
        }

        Span<byte> rest = stackalloc byte[14];
        if (stream.Read(rest) != 14)
        {
            return null;
        }

        var value = System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(rest[6..]);
        var sampleRate = (value >> 44) & 0xFFFFF;
        var totalSamples = value & 0xFFFFFFFFFL;
        return sampleRate > 0 ? totalSamples / (double)sampleRate : null;
    }

    /// <summary>
    /// The length from the <c>data</c> chunk size over the byte rate of the
    /// <c>fmt </c> chunk of a RIFF/WAVE file whose 12 header bytes were read
    /// already; the chunks are walked in order (an unknown chunk is skipped
    /// over its size, padded to an even offset).
    /// </summary>
    private static double? WavSeconds(Stream stream)
    {
        uint? byteRate = null;
        Span<byte> chunk = stackalloc byte[8];
        Span<byte> format = stackalloc byte[12];
        while (true)
        {
            if (stream.Read(chunk) != 8)
            {
                return null;
            }

            var size = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            if (chunk[..4].SequenceEqual("fmt "u8))
            {
                // the format and channel counts (2 + 2 bytes), the sample rate and the byte rate (4 + 4 bytes)
                if (stream.Read(format) != 12)
                {
                    return null;
                }

                byteRate = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(format[8..]);
                stream.Seek(Math.Max(0, (long)size - 12), SeekOrigin.Current);
            }
            else if (chunk[..4].SequenceEqual("data"u8))
            {
                return byteRate is > 0 ? size / (double)byteRate : null;
            }
            else
            {
                stream.Seek(size + (size & 1), SeekOrigin.Current);
            }
        }
    }

    /// <summary>Path of the whisper transcript, next to the audio.</summary>
    public static string TranscriptPath(string recordingsDir, string recordingId) =>
        Path.Combine(RecordingDir(recordingsDir, recordingId), "transcript.txt");

    /// <summary>
    /// Path of the uncorrected transcript copy the optional spelling
    /// correction works from (<c>transcript.raw.txt</c>). It is what makes
    /// the step idempotent: a transcript no newer than its raw copy has
    /// already been corrected (see <c>RecordingService.CorrectTranscriptAsync</c>).
    /// </summary>
    public static string RawTranscriptPath(string recordingsDir, string recordingId) =>
        Path.Combine(RecordingDir(recordingsDir, recordingId), "transcript.raw.txt");

    /// <summary>Path of the llama summary, next to the audio.</summary>
    public static string SummaryPath(string recordingsDir, string recordingId) =>
        Path.Combine(RecordingDir(recordingsDir, recordingId), "summary.md");

    /// <summary>
    /// Path of the summary card JSON the LLM produced (<c>summary.json</c>):
    /// the structured source the <c>summary.md</c> rendering, the HTML export
    /// and the card image are derived from. Absent when the summary is plain
    /// text (the model did not produce a usable card).
    /// </summary>
    public static string SummaryCardPath(string recordingsDir, string recordingId) =>
        Path.Combine(RecordingDir(recordingsDir, recordingId), "summary.json");

    /// <summary>
    /// Path of the summary card image (<c>summary.png</c>): the card rendered
    /// offline from <c>summary.json</c> right after the summary (see
    /// <c>RecordingService.CardImageRenderer</c>); absent when the card could
    /// not be rendered.
    /// </summary>
    public static string SummaryImagePath(string recordingsDir, string recordingId) =>
        Path.Combine(RecordingDir(recordingsDir, recordingId), "summary.png");

    /// <summary>
    /// Path of the summary card as an editable PowerPoint slide
    /// (<c>summary.pptx</c>): the card as native shapes on a 16:9 slide,
    /// written from <c>summary.json</c> right after the summary; absent for
    /// a plain text summary.
    /// </summary>
    public static string SummarySlidePath(string recordingsDir, string recordingId) =>
        Path.Combine(RecordingDir(recordingsDir, recordingId), "summary.pptx");

    /// <summary>
    /// Path of the summary card as a PDF (<c>summary.pdf</c>): the HTML card
    /// printed by the renderer next to the image (see
    /// <c>RecordingService.CardImageRenderer</c>); absent when the card could
    /// not be rendered.
    /// </summary>
    public static string SummaryPdfPath(string recordingsDir, string recordingId) =>
        Path.Combine(RecordingDir(recordingsDir, recordingId), "summary.pdf");

    /// <summary>True when the recording was fully processed already (transcript + summary exist).</summary>
    public static bool IsImported(string recordingsDir, string recordingId) =>
        File.Exists(TranscriptPath(recordingsDir, recordingId))
        && File.Exists(SummaryPath(recordingsDir, recordingId));

    /// <summary>One recording that already exists in the recordings directory.</summary>
    public sealed record LocalRecording(string Id, DateTime StartedAt, bool HasAudio, bool HasTranscript, bool HasSummary)
    {
        /// <summary>True when the recording is fully processed (audio + transcript + summary).</summary>
        public bool IsComplete => HasAudio && HasTranscript && HasSummary;
    }

    /// <summary>
    /// Scans the recordings directory for per-recording subdirectories: every
    /// directory that is named like a unix timestamp (recording ids) or that
    /// contains an audio file is reported. The start time comes from the id
    /// (timestamps) or from the audio file.
    /// </summary>
    public static IReadOnlyList<LocalRecording> ListLocal(string recordingsDir)
    {
        if (!Directory.Exists(recordingsDir))
        {
            return [];
        }

        var result = new List<LocalRecording>();
        foreach (var dir in Directory.EnumerateDirectories(recordingsDir).OrderBy(d => d, StringComparer.Ordinal))
        {
            var id = Path.GetFileName(dir);
            var isTimestamp = long.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unix);
            var audio = FindAudio(recordingsDir, id);
            if (isTimestamp is false && audio is null)
            {
                continue; // not a recording (no audio, no timestamp-style id)
            }

            var startedAt = isTimestamp
                ? DateTimeOffset.FromUnixTimeSeconds(unix).LocalDateTime
                : File.GetLastWriteTime(audio!);
            result.Add(new LocalRecording(
                id,
                startedAt,
                audio is not null,
                File.Exists(TranscriptPath(recordingsDir, id)),
                File.Exists(SummaryPath(recordingsDir, id))));
        }

        return result;
    }
}
