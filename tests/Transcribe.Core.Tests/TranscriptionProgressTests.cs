using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class TranscriptionProgressTests
{
    private static Recordings.LocalRecording Recording(bool audio = true, bool transcript = false, bool summary = false) =>
        new("1730000000", new DateTime(2024, 1, 2), audio, transcript, summary);

    [Fact]
    public void DescribeNext_CompletedRecordingIsImported()
    {
        var status = TranscriptionProgress.DescribeNext(
            Recording(transcript: true, summary: true), true, false, true, false, false, true, false);
        Assert.Equal("Imported", status);
    }

    [Fact]
    public void DescribeNext_EnhancementComesBeforeTranscription()
    {
        var status = TranscriptionProgress.DescribeNext(
            Recording(), true, false, true, false, false, true, false);
        Assert.Equal("Next: enhance audio", status);
    }

    [Fact]
    public void DescribeNext_NoTranscriptNeedsTranscription()
    {
        var status = TranscriptionProgress.DescribeNext(
            Recording(), true, true, true, false, false, true, false);
        Assert.Equal("Next: transcribe", status);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void DescribeNext_AttributionNeedsTimingsAndDiarization(bool timings, bool diarization)
    {
        var status = TranscriptionProgress.DescribeNext(
            Recording(transcript: true), false, false, true, timings, diarization, false, false);
        Assert.Equal("Next: attribute speakers", status);
    }

    [Fact]
    public void DescribeNext_SpellingCorrectionFollowsAttribution()
    {
        var status = TranscriptionProgress.DescribeNext(
            Recording(transcript: true), false, false, true, true, true, true, false);
        Assert.Equal("Next: correct spelling", status);
    }

    [Fact]
    public void DescribeNext_SummarizationIsTheDefaultLastStep()
    {
        var status = TranscriptionProgress.DescribeNext(
            Recording(transcript: true), false, false, true, true, true, true, true);
        Assert.Equal("Next: summarize", status);
    }

    [Fact]
    public void DescribeNext_DisabledOptionalStepsAreSkipped()
    {
        var status = TranscriptionProgress.DescribeNext(
            Recording(transcript: true), false, false, false, false, false, false, false);
        Assert.Equal("Next: summarize", status);
    }

    [Fact]
    public void RemainingSteps_ListsTheEnabledStepsThatAreMissingInOrder()
    {
        var steps = TranscriptionProgress.RemainingSteps(
            Recording(), true, false, true, false, true, true, false);
        Assert.Equal(
            [ProcessingStep.Enhance, ProcessingStep.Transcribe, ProcessingStep.Attribute, ProcessingStep.Correct, ProcessingStep.Summarize],
            steps);

        // a finished recording has nothing left
        Assert.Empty(TranscriptionProgress.RemainingSteps(
            Recording(transcript: true, summary: true), true, false, true, false, false, true, false));
    }

    [Theory]
    [InlineData(ProcessingStep.Import, "import")]
    [InlineData(ProcessingStep.Enhance, "enhance audio")]
    [InlineData(ProcessingStep.Transcribe, "transcribe")]
    [InlineData(ProcessingStep.Attribute, "attribute speakers")]
    [InlineData(ProcessingStep.Correct, "correct spelling")]
    [InlineData(ProcessingStep.Summarize, "summarize")]
    public void Label_NamesEveryStep(ProcessingStep step, string label)
    {
        Assert.Equal(label, TranscriptionProgress.Label(step));
    }
}
