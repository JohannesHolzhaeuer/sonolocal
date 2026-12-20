using System.Buffers.Binary;
using System.IO;
using Sonolocal.Core;

namespace Sonolocal.Core.Tests;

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

        // the summary starts after the transcription's estimated time: the
        // transcription's estimate is gone for good (the run is on schedule:
        // the summary's estimate is not scaled)
        timer.StepStarted(ProcessingStep.Summarize, Start.AddMinutes(2));
        Assert.Equal(45, timer.RemainingSeconds(Start.AddMinutes(2).AddSeconds(15)));
        Assert.Equal(135 + 45, timer.TotalSeconds(Start.AddMinutes(2).AddSeconds(15)));
    }

    // -- the real pace of the run ---------------------------------------------------------

    [Fact]
    public void StepProgress_TheStepsPaceProjectsItsEnd()
    {
        var timer = Timer((ProcessingStep.Transcribe, 100), (ProcessingStep.Summarize, 60));
        timer.Start(Start);
        timer.StepStarted(ProcessingStep.Transcribe, Start);

        // the model loads (no progress), then the step reports 10 % and 20 %:
        // 10 % took 100 s, so the other 80 % take 800 s - ten times the estimate
        timer.StepProgress(null, Start.AddSeconds(30));
        timer.StepProgress(10, Start.AddSeconds(100));
        timer.StepProgress(20, Start.AddSeconds(200));

        // 300 s in: 700 s of the step are left by its pace (its estimate would be over
        // long ago), and the summary counts fivefold (the pace factor's maximum)
        Assert.Equal(700 + 60 * RunTimer.MaxPaceFactor, timer.RemainingSeconds(Start.AddSeconds(300)));
        // the projected end counts down between the reports
        Assert.Equal(600 + 60 * RunTimer.MaxPaceFactor, timer.RemainingSeconds(Start.AddSeconds(400)));
        Assert.Equal(400 + 900, timer.TotalSeconds(Start.AddSeconds(400)));
    }

    [Fact]
    public void StepProgress_ScalesTheLaterStepsByTheRunsPace()
    {
        var timer = Timer((ProcessingStep.Transcribe, 100), (ProcessingStep.Summarize, 60));
        timer.Start(Start);
        timer.StepStarted(ProcessingStep.Transcribe, Start);

        // 10 % per 20 s: the step takes 200 s, twice its estimate
        timer.StepProgress(10, Start.AddSeconds(20));
        timer.StepProgress(20, Start.AddSeconds(40));

        // 140 s of the step are left (by its pace and by its doubled estimate alike), the summary takes twice its estimate
        Assert.Equal(140 + 120, timer.RemainingSeconds(Start.AddSeconds(60)));
    }

    [Fact]
    public void StepProgress_OneReportAloneDoesNotPaceTheStep()
    {
        var timer = Timer((ProcessingStep.Transcribe, 100), (ProcessingStep.Summarize, 60));
        timer.Start(Start);
        timer.StepStarted(ProcessingStep.Transcribe, Start);

        // one report says nothing about the pace (the model loads first): the estimates count
        timer.StepProgress(50, Start.AddSeconds(90));
        Assert.Equal(10 + 60, timer.RemainingSeconds(Start.AddSeconds(90)));
    }

    [Fact]
    public void StepProgress_ReportsWithoutARunningStepDoNotPace()
    {
        var timer = Timer((ProcessingStep.Transcribe, 100), (ProcessingStep.Summarize, 60));
        timer.Start(Start);

        // a step without an estimate reports its progress: nothing is paced
        timer.StepStarted(ProcessingStep.Enhance, Start);
        timer.StepProgress(10, Start.AddSeconds(10));
        timer.StepProgress(20, Start.AddSeconds(20));
        Assert.Equal(160, timer.RemainingSeconds(Start.AddSeconds(20)));

        // the estimated step starts afterwards: its own reports pace it from scratch
        timer.StepStarted(ProcessingStep.Transcribe, Start.AddSeconds(30));
        timer.StepProgress(10, Start.AddSeconds(40));
        timer.StepProgress(20, Start.AddSeconds(50));
        Assert.Equal(70 + 60, timer.RemainingSeconds(Start.AddSeconds(60))); // 10 % per 10 s: on schedule
    }

    [Fact]
    public void StepProgress_WithoutProgressOrAtZeroThePaceIsDropped()
    {
        var timer = Timer((ProcessingStep.Transcribe, 100), (ProcessingStep.Summarize, 60));
        timer.Start(Start);
        timer.StepStarted(ProcessingStep.Transcribe, Start);

        timer.StepProgress(10, Start.AddSeconds(100));
        timer.StepProgress(20, Start.AddSeconds(200));
        timer.StepProgress(null, Start.AddSeconds(250)); // the step does not tell anymore
        Assert.Equal(0 + 60, timer.RemainingSeconds(Start.AddSeconds(300)));

        timer.StepProgress(10, Start.AddSeconds(310));
        timer.StepProgress(20, Start.AddSeconds(320));
        timer.StepProgress(0, Start.AddSeconds(330)); // the step starts over (a retry)
        Assert.Equal(60, timer.RemainingSeconds(Start.AddSeconds(340)));
        timer.StepProgress(-1, Start.AddSeconds(350)); // a negative report is no progress either
        Assert.Equal(60, timer.RemainingSeconds(Start.AddSeconds(360)));
    }

    [Fact]
    public void StepProgress_ReportsAtTheSameMomentOrBackwardsDoNotPace()
    {
        var timer = Timer((ProcessingStep.Transcribe, 100), (ProcessingStep.Summarize, 60));
        timer.Start(Start);
        timer.StepStarted(ProcessingStep.Transcribe, Start);

        // two reports at the same moment: no time to measure the pace
        timer.StepProgress(10, Start.AddSeconds(100));
        timer.StepProgress(20, Start.AddSeconds(100));
        Assert.Equal(60, timer.RemainingSeconds(Start.AddSeconds(150)));

        // a report behind the first one (5 % after 10 %): no progress to measure the pace
        timer.StepProgress(5, Start.AddSeconds(200));
        Assert.Equal(60, timer.RemainingSeconds(Start.AddSeconds(250)));
    }

    [Fact]
    public void StepProgress_AboveHundredCountsAsTheWholeStep()
    {
        var timer = Timer((ProcessingStep.Transcribe, 100), (ProcessingStep.Summarize, 60));
        timer.Start(Start);
        timer.StepStarted(ProcessingStep.Transcribe, Start);

        // half the step at 100 s, all of it at 120 s: it takes 120 s (1.2 times its estimate)
        timer.StepProgress(50, Start.AddSeconds(100));
        timer.StepProgress(150, Start.AddSeconds(120));
        Assert.Equal(0 + 60 * 1.2, timer.RemainingSeconds(Start.AddSeconds(130)), 6);
    }

    [Fact]
    public void PaceFactor_TheStepsThatAreOverSlowTheLaterOnes()
    {
        // the transcription took twice its estimate: the summary counts twice
        var slow = Timer((ProcessingStep.Transcribe, 120), (ProcessingStep.Summarize, 60));
        slow.Start(Start);
        slow.StepStarted(ProcessingStep.Transcribe, Start);
        slow.StepStarted(ProcessingStep.Summarize, Start.AddSeconds(240));
        Assert.Equal(120 - 15, slow.RemainingSeconds(Start.AddSeconds(255)));
        Assert.Equal(255 + 105, slow.TotalSeconds(Start.AddSeconds(255)));

        // a transcription that took ten times its estimate: the summary counts fivefold at most
        var verySlow = Timer((ProcessingStep.Transcribe, 120), (ProcessingStep.Summarize, 60));
        verySlow.Start(Start);
        verySlow.StepStarted(ProcessingStep.Transcribe, Start);
        verySlow.StepStarted(ProcessingStep.Summarize, Start.AddSeconds(1200));
        Assert.Equal(60 * RunTimer.MaxPaceFactor - 15, verySlow.RemainingSeconds(Start.AddSeconds(1215)));

        // a transcription that took half its estimate: the estimates stay the floor
        var fast = Timer((ProcessingStep.Transcribe, 120), (ProcessingStep.Summarize, 60));
        fast.Start(Start);
        fast.StepStarted(ProcessingStep.Transcribe, Start);
        fast.StepStarted(ProcessingStep.Summarize, Start.AddSeconds(60));
        Assert.Equal(45, fast.RemainingSeconds(Start.AddSeconds(75)));
    }

    [Fact]
    public void PaceFactor_AStepWithoutAnEstimateIsNotThePace()
    {
        // a step estimated at nothing: it divides by nothing - the estimates stay unscaled
        var timer = Timer((ProcessingStep.Transcribe, 0), (ProcessingStep.Summarize, 60));
        timer.Start(Start);
        timer.StepStarted(ProcessingStep.Transcribe, Start);
        timer.StepStarted(ProcessingStep.Summarize, Start.AddSeconds(300));
        Assert.Equal(45, timer.RemainingSeconds(Start.AddSeconds(315)));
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
            [("1730000000", null, false, false, false, null), ("1730000001", null, false, false, false, null), ("1730000002", null, false, false, false, null)],
            lib.RecordingsDir, Whisper, Llama, "cpu", "cpu");

        Assert.Equal(
            [ProcessingStep.Transcribe, ProcessingStep.Summarize, ProcessingStep.Transcribe, ProcessingStep.Summarize],
            estimates.Select(e => e.Step));
        Assert.Equal(Models.EstimateMinutes(Whisper, 10, "cpu")!.Value * 60, estimates[0].Seconds, 6);
        Assert.Equal(Models.EstimateMinutes(Whisper, 2, "cpu")!.Value * 60, estimates[2].Seconds, 6);
    }
}
