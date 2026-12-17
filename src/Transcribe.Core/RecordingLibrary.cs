using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Transcribe.Core;

/// <summary>
/// One recording of the library as the start page lists it: the display
/// title (the summary card's title once there is a card, else the recording
/// id), the audio file's name, the next pending step (or "Imported"), the
/// recording date (the one the user picked, else the audio file's, else the
/// recording id's), the name of the profile saved for the recording (<see
/// cref="null"/> = none; a name that no longer matches a saved profile is
/// shown as it is), and the paths of the files the page opens. A finished
/// recording (its summary exists) is <see cref="IsComplete"/>.
/// </summary>
public sealed record LibraryEntry(
    string Id,
    DateTime StartedAt,
    string Title,
    string FileName,
    string Status,
    bool IsComplete,
    string DirectoryPath,
    string AudioPath,
    string SummaryPath,
    bool HasSummary,
    string CardPath,
    string ImagePath,
    bool HasImage,
    string PdfPath,
    bool HasDerived,
    string? ProfileName = null)
{
    /// <summary>
    /// The tags of the recording's summary card (see <see cref="SummaryCard.Tags"/>)
    /// as one text, one tag per line: a text (not a list) so two entries of
    /// the same recording compare equal. Empty without a card or without tags.
    /// </summary>
    public string TagsText { get; init; } = "";

    /// <summary>The tags of the recording (the lines of <see cref="TagsText"/>); empty without any.</summary>
    public IReadOnlyList<string> Tags => TagsText.Length == 0 ? [] : TagsText.Split('\n');
}

/// <summary>
/// The recordings library: every recording of the recordings directory with
/// the display fields the start page needs. Which step is next (and whether
/// the recording is finished) follows the same idempotency rules as the
/// processing run (<see cref="TranscriptionProgress.DescribeNext"/>): the
/// recording's saved profile decides the optional steps, the run-wide
/// settings are the fallback.
/// </summary>
public static class RecordingLibrary
{
    /// <summary>
    /// Every recording in <paramref name="recordingsDir"/>, newest first.
    /// <paramref name="baseDir"/> holds the saved per-recording settings
    /// (<see langword="null"/> = no saved settings); <paramref name="profiles"/>
    /// are the saved profiles a recording can be assigned to.
    /// </summary>
    public static IReadOnlyList<LibraryEntry> List(
        string recordingsDir,
        string? baseDir = null,
        IReadOnlyList<Profile>? profiles = null,
        bool audioEnhance = true,
        bool speakerAttribution = false)
    {
        profiles ??= [];
        return Recordings.ListLocal(recordingsDir)
            .Select(recording => Entry(recording, recordingsDir, baseDir, profiles, audioEnhance, speakerAttribution))
            .OrderByDescending(entry => entry.StartedAt) // the date shown, picked or not
            .ToList();
    }

    /// <summary>
    /// The library entry of the recording <paramref name="id"/> in
    /// <paramref name="recordingsDir"/> with the arguments of <see
    /// cref="List"/>, read again as it is now (the entry of a recording whose
    /// files a run just changed); <see langword="null"/> when there is no such
    /// recording.
    /// </summary>
    public static LibraryEntry? Find(
        string recordingsDir,
        string id,
        string? baseDir = null,
        IReadOnlyList<Profile>? profiles = null,
        bool audioEnhance = true,
        bool speakerAttribution = false)
    {
        var recording = Recordings.ListLocal(recordingsDir).FirstOrDefault(r => r.Id == id);
        return recording is null
            ? null
            : Entry(recording, recordingsDir, baseDir, profiles, audioEnhance, speakerAttribution);
    }

    /// <summary>
    /// Which optional outputs of a recording exist: the improved audio, the
    /// transcript's per-line timing (the TSV sidecar of the transcription),
    /// the speaker diarization (<c>speakers.rttm</c>) and whether the
    /// transcript was corrected already (it is no newer than its uncorrected
    /// copy). The same files decide the next step (<see cref="Entry"/>) and
    /// the estimate of the steps left (<see cref="ProcessingEstimate"/>).
    /// </summary>
    internal static (bool Enhanced, bool Timings, bool Diarization, bool Corrected) OutputsOf(
        string recordingsDir, string id)
    {
        var transcript = Recordings.TranscriptPath(recordingsDir, id);
        var tsv = Path.ChangeExtension(transcript, null) + ".tsv";
        var raw = Recordings.RawTranscriptPath(recordingsDir, id);
        return (
            NonEmpty(Recordings.EnhancedAudioPath(recordingsDir, id)),
            NonEmpty(tsv) && Diarization.ParseTsv(File.ReadAllText(tsv)).Count > 0,
            NonEmpty(Diarization.RtFileFor(recordingsDir, id)),
            NonEmpty(raw) && File.GetLastWriteTimeUtc(transcript) <= File.GetLastWriteTimeUtc(raw));
    }

    /// <summary>
    /// The library entry of one recording (see <see cref="LibraryEntry"/>);
    /// <paramref name="baseDir"/> holds the saved per-recording settings
    /// (<see langword="null"/> = no saved settings).
    /// </summary>
    public static LibraryEntry Entry(
        Recordings.LocalRecording recording,
        string recordingsDir,
        string? baseDir = null,
        IReadOnlyList<Profile>? profiles = null,
        bool audioEnhance = true,
        bool speakerAttribution = false)
    {
        profiles ??= [];
        var id = recording.Id;
        // the recording's profile decides the optional steps (the run-wide
        // settings are the fallback); a deleted profile applies none
        var saved = baseDir is null ? null : AppState.LoadFileSettings(id, baseDir);
        var profile = saved?.Profile is { } name
            ? profiles.FirstOrDefault(p => p.Name == name)
            : null;
        var (enhanced, timings, diarization, corrected) = OutputsOf(recordingsDir, id);
        var summary = Recordings.SummaryPath(recordingsDir, id);
        var hasSummary = NonEmpty(summary);
        var status = TranscriptionProgress.DescribeNext(
            recording with { HasSummary = hasSummary },
            profile?.AudioEnhance ?? audioEnhance,
            enhanced,
            profile?.SpeakerAttribution ?? speakerAttribution,
            timings,
            diarization,
            profile?.SpellingCorrection ?? false,
            corrected);

        // the card's title names the recording once there is a card
        var card = Recordings.SummaryCardPath(recordingsDir, id);
        var parsed = NonEmpty(card) ? SummaryCardParser.Parse(File.ReadAllText(card)) : null;
        var title = parsed?.Title;
        var tags = parsed is null ? [] : parsed.Tags;
        var audio = Recordings.FindAudio(recordingsDir, id);
        var image = Recordings.SummaryImagePath(recordingsDir, id);
        return new LibraryEntry(
            id,
            saved?.Date ?? recording.StartedAt, // the date the user picked, else the audio's (or the id's)
            string.IsNullOrWhiteSpace(title) ? id : title!,
            audio is null ? id : Path.GetFileName(audio),
            status,
            hasSummary,
            Recordings.RecordingDir(recordingsDir, id),
            audio ?? Recordings.AudioPath(recordingsDir, id),
            summary,
            hasSummary,
            card,
            image,
            NonEmpty(image),
            Recordings.SummaryPdfPath(recordingsDir, id),
            RecordingResetter.DerivedFiles(recordingsDir, id).Count > 0,
            saved?.Profile)
        {
            TagsText = tags.Count > 0 ? string.Join("\n", tags) : "",
        };
    }

    /// <summary>
    /// The text a full-text search matches a recording's entry against: the
    /// summary (<c>summary.md</c>) and the transcript (<c>transcript.txt</c>)
    /// of the recording, each when it exists (a recording without either
    /// gives an empty text). Reading the files is the operating system's
    /// work, so this seam is excluded from the coverage.
    /// </summary>
    [ExcludeFromCodeCoverage]
    public static string FullText(LibraryEntry entry)
    {
        var builder = new StringBuilder();
        foreach (var path in new[] { entry.SummaryPath, Path.Combine(entry.DirectoryPath, "transcript.txt") })
        {
            if (NonEmpty(path))
            {
                builder.AppendLine(File.ReadAllText(path));
            }
        }

        return builder.ToString();
    }

    /// <summary>True when the file exists and is not empty.</summary>
    internal static bool NonEmpty(string path) => File.Exists(path) && new FileInfo(path).Length > 0;
}
