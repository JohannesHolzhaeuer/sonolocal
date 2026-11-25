using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class SummarizerTests
{
    // Joined (not a multi-line raw string): a raw string would inherit the
    // file's line endings, which differ between local checkouts and CI.
    private static readonly string RealisticStdout = string.Join(
        "\n",
        new[]
        {
            "",
            "",
            "Loading model...",
            "",
            "██ ██",
            "build      : b12681-d141011c2",
            "model      : m.gguf",
            "",
            "> Write a summary of the transcript below.",
            "<<TRANSCRIPT",
            "hello world",
            "TRANSCRIPT>>>",
            "Overview sentence.",
            "- a key point",
            "",
            "[ Prompt: 297.0 t/s | Generation: 34.2 t/s ]",
        });

    [Fact]
    public void BuildCommand_UsesSingleTurnNonInteractiveFlags()
    {
        var command = Summarizer.BuildCommand("llama-cli", "m.gguf", "prompt.txt", 8);
        Assert.Equal(
            new[]
            {
                "llama-cli", "-m", "m.gguf", "-f", "prompt.txt", "-st",
                "--no-display-prompt", "--no-warmup",
                "-c", "16384", "-n", "1024", "--temp", "0.3", "-t", "8",
            },
            command);
    }

    [Fact]
    public void BuildPrompt_ContainsTheTranscriptAndEndsAtTheMarker()
    {
        var prompt = Summarizer.BuildPrompt("  hello world  ");
        Assert.Contains("hello world", prompt);
        Assert.EndsWith(Summarizer.Marker + "\n", prompt);
        Assert.Contains("same language as the transcript", prompt);
    }

    [Fact]
    public void BuildPrompt_TruncatesVeryLongTranscripts()
    {
        var longText = new string('a', Summarizer.MaxTranscriptChars + 100);
        var prompt = Summarizer.BuildPrompt(longText);
        Assert.Contains("[... transcript truncated ...]", prompt);
        Assert.DoesNotContain(new string('a', Summarizer.MaxTranscriptChars + 100), prompt);
        // the transcript is cut to MaxTranscriptChars; the instructions add a fixed prefix
        Assert.True(prompt.Length <= Summarizer.MaxTranscriptChars + 1000);
    }

    [Fact]
    public void ExtractSummary_StripsBannerPromptEchoAndTiming()
    {
        Assert.Equal("Overview sentence.\n- a key point", Summarizer.ExtractSummary(RealisticStdout));
    }

    [Fact]
    public void ExtractSummary_WithoutTimingLine()
    {
        var output = "banner\n> <<TRANSCRIPT\nx\n" + Summarizer.Marker + "\njust the summary";
        Assert.Equal("just the summary", Summarizer.ExtractSummary(output));
    }

    [Fact]
    public void ExtractSummary_MissingMarkerThrows()
    {
        var exc = Assert.Throws<ProcessingException>(() => Summarizer.ExtractSummary("no marker here"));
        Assert.Contains("could not locate the model output", exc.Message);
    }

    [Fact]
    public async Task Summarize_WritesTheExtractedSummary()
    {
        using var dir = new TempDir();
        var transcriptPath = dir.CreateFile("transcript.txt", "hello world");
        var outPath = Path.Combine(dir.Path, "summary.md");
        var promptDir = Path.Combine(dir.Path, "prompts");
        var seenPrompt = "";
        var runner = (SystemDetector.Runner)((cmd, _, _) =>
        {
            var promptFile = cmd[Array.IndexOf(cmd, "-f") + 1];
            seenPrompt = File.ReadAllText(promptFile);
            return (0, RealisticStdout);
        });
        var milestones = new List<string>();

        var path = Summarizer.Summarize(
            "llama", "m.gguf", transcriptPath, outPath, runner, milestones.Add, 4, promptDir: promptDir);

        Assert.Equal(outPath, path);
        Assert.Equal("Overview sentence.\n- a key point\n", File.ReadAllText(outPath));
        Assert.Contains("hello world", seenPrompt);
        Assert.Contains("summarizing ...", milestones);
        // the scratch prompt file is cleaned up
        Assert.Empty(Directory.GetFiles(promptDir));
    }

    [Fact]
    public void Summarize_EmptyTranscriptThrows()
    {
        using var dir = new TempDir();
        var transcriptPath = dir.CreateFile("transcript.txt", "   \n  ");
        var exc = Assert.Throws<ProcessingException>(() =>
            Summarizer.Summarize(
                "llama", "m.gguf", transcriptPath, Path.Combine(dir.Path, "s.md"),
                (_, _, _) => (0, ""), _ => { }, 1, promptDir: dir.Path));
        Assert.Contains("the transcript is empty", exc.Message);
    }

    [Fact]
    public void Summarize_NonZeroExitThrowsWithTail()
    {
        using var dir = new TempDir();
        var exc = Assert.Throws<ProcessingException>(() =>
            Summarizer.Summarize(
                "llama", "m.gguf", dir.CreateFile("t.txt", "x"), Path.Combine(dir.Path, "s.md"),
                (_, _, _) => (3, "model error"), _ => { }, 1, promptDir: dir.Path));
        Assert.Contains("llama failed (exit code 3)", exc.Message);
        Assert.Contains("model error", exc.Message);
    }

    [Fact]
    public void Summarize_NoExtractableOutputThrows()
    {
        using var dir = new TempDir();
        // the echoed prompt (and thus the marker) is missing from the output
        var exc = Assert.Throws<ProcessingException>(() =>
            Summarizer.Summarize(
                "llama", "m.gguf", dir.CreateFile("t.txt", "x"), Path.Combine(dir.Path, "s.md"),
                (_, _, _) => (0, "only a banner"), _ => { }, 1, promptDir: dir.Path));
        Assert.Contains("could not locate the model output", exc.Message);
        Assert.False(File.Exists(Path.Combine(dir.Path, "s.md")));
    }

    [Fact]
    public void Summarize_EmptyGenerationThrows()
    {
        using var dir = new TempDir();
        var output = "> prompt " + Summarizer.Marker + "\n   \n[ Prompt: 1.0 t/s | Generation: 1.0 t/s ]";
        var exc = Assert.Throws<ProcessingException>(() =>
            Summarizer.Summarize(
                "llama", "m.gguf", dir.CreateFile("t.txt", "x"), Path.Combine(dir.Path, "s.md"),
                (_, _, _) => (0, output), _ => { }, 1, promptDir: dir.Path));
        Assert.Contains("produced no summary", exc.Message);
        Assert.False(File.Exists(Path.Combine(dir.Path, "s.md")));
    }
}
