using System.Buffers.Binary;
using System.IO;
using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class RunTimerTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 15, 10, 0, 0, TimeSpan.Zero);

    private static RunTimer Timer(params (ProcessingStep Step, double EstimateSeconds)[] steps) => new(steps);

    [Fact]
    public void Elapsed_CountsFromTheStart()
    {
        var timer = Timer();
        Assert.Equal(0, timer.ElapsedSeconds(Start.AddMinutes(5))); // not started
        Assert.False(timer.IsStarted);

        timer.Start(Start);
        Assert.True(timer.IsStarted);
        Assert.Equal(90, timer.ElapsedSeconds(Start.AddSeconds(90)));
        Assert.Equal(0, timer.ElapsedSeconds(Start.AddMinutes(-3))); // never negative
    }

    [Fact]
    public void Start_KeepsTheFirstStart()
    {
        var timer = Timer();
        timer.Start(Start);
        timer.Start(Start.AddMinutes(10)); // a retried run continues to count

        Assert.Equal(600, timer.ElapsedSeconds(Start.AddMinutes(10)));
    }

    [Fact]
    public void Remaining_IsTheSumOfTheEstimatesBeforeTheRun()
    {
        var timer = Timer((ProcessingStep.Transcribe, 120), (ProcessingStep.Summarize, 60));
        timer.Start(Start);

        Assert.True(timer.HasEstimate);
        Assert.Equal(180, timer.RemainingSeconds(Start.AddSeconds(30)));
        Assert.Equal(210, timer.TotalSeconds(Start.AddSeconds(30))); // elapsed + left
    }

    [Fact]
    public void StepStarted_CountsTheRunningStepDownAndKeepsTheLaterOnes()
    {
        var timer = Timer((ProcessingStep.Transcribe, 120), (ProcessingStep.Summarize, 60));
        timer.Start(Start);

        timer.StepStarted(ProcessingStep.Transcribe, Start.AddSeconds(10));
        Assert.Equal(100 + 60, timer.RemainingSeconds(Start.AddSeconds(30))); // 20 s of the transcription gone

        // the transcription took longer than estimated: nothing of it is left, the rest stays
        Assert.Equal(60, timer.RemainingSeconds(Start.AddMinutes(3)));

        // the summary starts: the transcription's estimate is gone for good
        timer.StepStarted(ProcessingStep.Summarize, Start.AddMinutes(4));
        Assert.Equal(45, timer.RemainingSeconds(Start.AddMinutes(4).AddSeconds(15)));
        Assert.Equal(255 + 45, timer.TotalSeconds(Start.AddMinutes(4).AddSeconds(15)));
    }

    [Fact]
    public void StepStarted_IgnoresAStepThatIsNotTheNextEstimatedOne()
    {
        var timer = Timer((ProcessingStep.Transcribe, 120), (ProcessingStep.Summarize, 60));
        timer.Start(Start);

        // the audio improvement runs first (it has no estimate): nothing changes
        timer.StepStarted(ProcessingStep.Enhance, Start);
        Assert.Equal(180, timer.RemainingSeconds(Start.AddSeconds(5)));

        // a step that is estimated later does not start out of turn
        timer.StepStarted(ProcessingStep.Summarize, Start.AddSeconds(5));
        Assert.Equal(180, timer.RemainingSeconds(Start.AddSeconds(5)));

        // the transcription still gets its estimate
        timer.StepStarted(ProcessingStep.Transcribe, Start.AddSeconds(5));
        Assert.Equal(120 + 60, timer.RemainingSeconds(Start.AddSeconds(5)));
    }

    [Fact]
    public void StepStarted_ReplacesARunningStepWithAnUnestimatedOne()
    {
        var timer = Timer((ProcessingStep.Transcribe, 120));
        timer.Start(Start);
        timer.StepStarted(ProcessingStep.Transcribe, Start);

        // the speaker attribution follows the transcription: the transcription's estimate no longer counts
        timer.StepStarted(ProcessingStep.Attribute, Start.AddSeconds(50));
        Assert.Equal(0, timer.RemainingSeconds(Start.AddSeconds(50)));
        Assert.False(timer.HasEstimate);
    }

    [Fact]
    public void Finish_DropsWhatNeverRan()
    {
        var timer = Timer((ProcessingStep.Transcribe, 120), (ProcessingStep.Summarize, 60));
        timer.Start(Start);
        timer.StepStarted(ProcessingStep.Transcribe, Start);

        timer.Finish();

        Assert.False(timer.HasEstimate);
        Assert.Equal(0, timer.RemainingSeconds(Start.AddMinutes(1)));
        Assert.Equal(60, timer.ElapsedSeconds(Start.AddMinutes(1)));
        Assert.Equal(60, timer.TotalSeconds(Start.AddMinutes(1)));
    }

    [Theory]
    [InlineData(0, "0 s")]
    [InlineData(44.6, "45 s")]
    [InlineData(59.4, "59 s")]
    [InlineData(200, "3 min 20 s")]
    [InlineData(3599, "59 min 59 s")]
    [InlineData(3600, "1 h 00 min")]
    [InlineData(3725, "1 h 02 min")]
    [InlineData(-5, "0 s")]
    [InlineData(double.NaN, "0 s")]
    [InlineData(double.PositiveInfinity, "0 s")]
    public void Format_ShowsSecondsMinutesAndHours(double seconds, string expected)
    {
        Assert.Equal(expected, RunTimer.Format(seconds));
    }

    // -- the length of the audio and the estimate of the steps left ------------------------

    private sealed class Library : IDisposable
    {
        private readonly TempDir _tmp = new("estimate");

        public string RecordingsDir => Path.Combine(_tmp.Path, "recordings");

        public string TempPath => _tmp.Path;

        public Library()
        {
            Directory.CreateDirectory(RecordingsDir);
        }

        /// <summary>Writes the recording's audio as a FLAC header of the given length (and nothing else).</summary>
        public string Flac(string id, double seconds, uint sampleRate = 16000)
        {
            // "fLaC", then the first metadata block: STREAMINFO (type 0, 34 bytes) -
            // block and frame sizes (10 bytes), then the sample rate (20 bits) and
            // the total sample count (36 bits) in 8 big-endian bytes
            var streamInfo = new byte[34];
            BinaryPrimitives.WriteUInt64BigEndian(
                streamInfo.AsSpan(10), ((ulong)sampleRate << 44) | ((ulong)(seconds * sampleRate) & 0xFFFFFFFFFL));
            return Write(id, "flac", [.. "fLaC"u8, 0x00, 0x00, 0x00, 34, .. streamInfo]);
        }

        /// <summary>Writes the recording's audio as a PCM wave file header of the given length (and nothing else).</summary>
        public string Wave(string id, double seconds, uint sampleRate = 16000, bool withListChunk = false) =>
            Write(id, "wav", PcmWave(seconds, sampleRate, withListChunk));

        public string Write(string id, string extension, byte[] bytes)
        {
            var dir = Path.Combine(RecordingsDir, id);
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, id + "." + extension);
            File.WriteAllBytes(path, bytes);
            return path;
        }

        public string Text(string id, string file, string content = "x")
        {
            var dir = Path.Combine(RecordingsDir, id);
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, file);
            File.WriteAllText(path, content);
            return path;
        }

        public void Dispose() => _tmp.Dispose();
    }

    /// <summary>
    /// A RIFF/WAVE header for PCM audio of the given length (16 kHz, mono,
    /// 16 bit) and nothing else; <paramref name="withListChunk"/> puts an
    /// unknown chunk of an odd size (and its pad byte) in front of the format.
    /// </summary>
    private static byte[] PcmWave(double seconds, uint sampleRate = 16000, bool withListChunk = false)
    {
        const uint byteRate = 32000; // 16 kHz, mono, 16 bit
        var bytes = new List<byte>();
        bytes.AddRange("RIFF"u8);
        bytes.AddRange(BitConverter.GetBytes(36u + (uint)(seconds * byteRate)));
        bytes.AddRange("WAVE"u8);
        if (withListChunk)
        {
            bytes.AddRange("LIST"u8);
            bytes.AddRange(BitConverter.GetBytes(3u)); // an odd size, padded to an even offset
            bytes.AddRange("abc"u8);
            bytes.AddRange("\0"u8); // the pad byte of an odd-sized chunk
        }

        bytes.AddRange("fmt "u8);
        bytes.AddRange(BitConverter.GetBytes(16u));
        bytes.AddRange(BitConverter.GetBytes((ushort)1)); // PCM
        bytes.AddRange(BitConverter.GetBytes((ushort)1)); // mono
        bytes.AddRange(BitConverter.GetBytes(sampleRate));
        bytes.AddRange(BitConverter.GetBytes(byteRate));
        bytes.AddRange(BitConverter.GetBytes((ushort)2)); // block align
        bytes.AddRange(BitConverter.GetBytes((ushort)16)); // bits per sample
        bytes.AddRange("data"u8);
        bytes.AddRange(BitConverter.GetBytes((uint)(seconds * byteRate)));
        return [.. bytes];
    }

    private static readonly ModelInfo Whisper = Models.WhisperModels[0];
    private static readonly ModelInfo Llama = Models.LlamaModels[0];

    [Fact]
    public void AudioSeconds_ReadsAFlacHeader()
    {
        using var lib = new Library();
        lib.Flac("1730000000", 90);

        Assert.Equal(90, Recordings.AudioSeconds(Path.Combine(lib.RecordingsDir, "1730000000", "1730000000.flac")));
    }

    [Fact]
    public void AudioSeconds_ReadsAWaveHeader()
    {
        using var lib = new Library();
        lib.Wave("1730000000", 10);
        lib.Wave("1730000001", 7.5, withListChunk: true); // the unknown chunk is skipped (its odd size padded)

        Assert.Equal(10, Recordings.AudioSeconds(Path.Combine(lib.RecordingsDir, "1730000000", "1730000000.wav")));
        Assert.Equal(7.5, Recordings.AudioSeconds(Path.Combine(lib.RecordingsDir, "1730000001", "1730000001.wav")));
    }

    [Fact]
    public void AudioSeconds_IsUnknownForOtherOrBrokenFiles()
    {
        using var lib = new Library();
        lib.Text("1730000000", "1730000000.mp3", "not a header to read");
        Assert.Null(Recordings.AudioSeconds(Path.Combine(lib.RecordingsDir, "1730000000", "1730000000.mp3")));

        lib.Text("1730000001", "a.flac", "fLaC");
        Assert.Null(Recordings.AudioSeconds(Path.Combine(lib.RecordingsDir, "1730000001", "a.flac"))); // cut off

        var padding = lib.Write("1730000002", "flac", [.. "fLaC"u8, 0x02, 0x00, 0x00, 0x22, .. new byte[34]]);
        Assert.Null(Recordings.AudioSeconds(padding)); // a padding block, not STREAMINFO

        var rateless = lib.Write("1730000003", "flac", [.. "fLaC"u8, 0x80, 0x00, 0x00, 0x22, .. new byte[34]]);
        Assert.Null(Recordings.AudioSeconds(rateless)); // a zero sample rate

        var cutSizes = lib.Write("1730000004", "flac", [.. "fLaC"u8, 0x00, 0x00, 0x00, 0x22, 0x01, 0x02]);
        Assert.Null(Recordings.AudioSeconds(cutSizes)); // cut off in the sizes

        var cutRate = lib.Write("1730000005", "flac", [.. "fLaC"u8, 0x00, 0x00, 0x00, 0x22, .. new byte[14]]);
        Assert.Null(Recordings.AudioSeconds(cutRate)); // cut off in the rate and total

        var noChunks = lib.Write("1730000006", "wav", [.. "RIFF\0\0\0\0WAVE"u8]);
        Assert.Null(Recordings.AudioSeconds(noChunks)); // no chunks

        var cutChunk = lib.Write("1730000007", "wav", [.. "RIFF\0\0\0\0WAVEfmt "u8]);
        Assert.Null(Recordings.AudioSeconds(cutChunk)); // the chunk header cut off

        var cutFormat = lib.Write("1730000008", "wav", [.. "RIFF\0\0\0\0WAVEfmt \0\0\0\0data\0\0\0\0"u8]);
        Assert.Null(Recordings.AudioSeconds(cutFormat)); // cut off in the format

        var ratelessWave = lib.Write("1730000009", "wav",
            [.. "RIFF\0\0\0\0WAVEfmt \x10\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0data\x80\x3e\0\0"u8]);
        Assert.Null(Recordings.AudioSeconds(ratelessWave)); // a zero byte rate

        var noFormat = lib.Write("1730000011", "wav", [.. "RIFF\0\0\0\0WAVEdata\0\0\0\0"u8]);
        Assert.Null(Recordings.AudioSeconds(noFormat)); // the samples come before the format: no byte rate

        lib.Text("1730000010", "a.flac", "short");
        Assert.Null(Recordings.AudioSeconds(Path.Combine(lib.RecordingsDir, "1730000010", "a.flac"))); // too short for a header

        Assert.Null(Recordings.AudioSeconds(Path.Combine(lib.TempPath, "missing.flac"))); // no file
    }

    [Fact]
    public void Estimate_ListsTheMissingStepsFromTheAudioLength()
    {
        using var lib = new Library();
        lib.Flac("1730000000", 600); // 10 minutes
        lib.Text("1730000000", "transcript.txt", "text");

        var estimates = ProcessingEstimate.ForRecording(
            lib.RecordingsDir, "1730000000", audioEnhance: true, attributeSpeakers: true, spellingCorrection: true,
            Whisper, Llama, "cpu", "cpu");

        // the enhancement and the attribution have no estimate; the correction and the summary remain
        Assert.Equal([ProcessingStep.Correct, ProcessingStep.Summarize], estimates.Select(e => e.Step));
        Assert.Equal(160 * 10 / Models.Speed(Llama, "cpu"), estimates[0].Seconds, 6); // the transcript, re-emitted
        Assert.Equal(Models.EstimateMinutes(Llama, 10, "cpu")!.Value * 60, estimates[1].Seconds, 6);
    }

    [Fact]
    public void Estimate_TranscribesWithWhisperOnItsBackend()
    {
        using var lib = new Library();
        lib.Wave("1730000000", 120);

        var estimates = ProcessingEstimate.ForRecording(
            lib.RecordingsDir, "1730000000", false, false, false, Whisper, Llama, "cuda", "cpu");

        Assert.Equal([ProcessingStep.Transcribe, ProcessingStep.Summarize], estimates.Select(e => e.Step));
        Assert.Equal(Models.EstimateMinutes(Whisper, 2, "cuda")!.Value * 60, estimates[0].Seconds, 6);
    }

    [Fact]
    public void Estimate_IsEmptyWithoutAnAudioLength()
    {
        using var lib = new Library();
        lib.Text("1730000000", "1730000000.mp3", "mp3"); // no header to read
        Assert.Empty(ProcessingEstimate.ForRecording(
            lib.RecordingsDir, "1730000000", false, false, false, Whisper, Llama, "cpu", "cpu"));

        using var none = new Library(); // no audio at all
        Assert.Empty(ProcessingEstimate.ForRecording(
            none.RecordingsDir, "1730000000", false, false, false, Whisper, Llama, "cpu", "cpu"));
    }

    [Fact]
    public void Estimate_OfAnImportTakesTheSourceFilesLength()
    {
        using var lib = new Library();
        var source = Path.Combine(lib.TempPath, "picked.wav");
        File.WriteAllBytes(source, PcmWave(300)); // outside the recordings directory

        var estimates = ProcessingEstimate.ForRecording(
            lib.RecordingsDir, "1730000000", false, false, false, Whisper, Llama, "cpu", "cpu", source);

        Assert.Equal([ProcessingStep.Transcribe, ProcessingStep.Summarize], estimates.Select(e => e.Step));
        Assert.Equal(Models.EstimateMinutes(Whisper, 5, "cpu")!.Value * 60, estimates[0].Seconds, 6);
    }

    [Fact]
    public void Estimate_IsEmptyForAFinishedRecording()
    {
        using var lib = new Library();
        lib.Flac("1730000000", 600);
        lib.Text("1730000000", "transcript.txt");
        lib.Text("1730000000", "summary.md");

        Assert.Empty(ProcessingEstimate.ForRecording(
            lib.RecordingsDir, "1730000000", false, false, false, Whisper, Llama, "cpu", "cpu"));
    }

    [Fact]
    public void Estimate_ForRun_ChainsTheRecordingsInOrder()
    {
        using var lib = new Library();
        lib.Flac("1730000000", 600);
        lib.Flac("1730000001", 120);
        lib.Flac("1730000002", 30);
        lib.Text("1730000002", "summary.md"); // finished: nothing to do

        var estimates = ProcessingEstimate.ForRun(
            [("1730000000", null, false, false, false), ("1730000001", null, false, false, false), ("1730000002", null, false, false, false)],
            lib.RecordingsDir, Whisper, Llama, "cpu", "cpu");

        Assert.Equal(
            [ProcessingStep.Transcribe, ProcessingStep.Summarize, ProcessingStep.Transcribe, ProcessingStep.Summarize],
            estimates.Select(e => e.Step));
        Assert.Equal(Models.EstimateMinutes(Whisper, 10, "cpu")!.Value * 60, estimates[0].Seconds, 6);
        Assert.Equal(Models.EstimateMinutes(Whisper, 2, "cpu")!.Value * 60, estimates[2].Seconds, 6);
    }
}
