using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class SummarizerTests
{
    private static readonly string[] ExpectedCommand =
    [
        "llama-cli", "-m", "m.gguf", "-f", "prompt.txt", "-st",
        "--no-display-prompt", "--no-warmup",
        "-c", "32768", "-n", "4096",
        "-ctk", "q8_0", "-ctv", "q8_0",
        "--temp", "0.3", "-t", "8",
    ];
    private static readonly string[] ExpectedLogLines = ["generated text line", "llama banner line"];
    private static readonly string[] TruncatedPromptLines =
    [
        "banner", "> /no_think", "Write a summary of the transcript below.", "<<TRANSCRIPT",
        "So, naja, gut. Dann sind wir ... (truncated)", "Overview sentence.", "- a key point", "",
        "[ Prompt: 297.0 t/s | Generation: 34.2 t/s ]",
    ];
    private static readonly string[] RealisticLines =
    [
        "", "", "Loading model...", "", "██ ██", "build      : b12681-d141011c2", "model      : m.gguf", "",
        "> Write a summary of the transcript below.", "<<TRANSCRIPT", "hello world", "TRANSCRIPT>>>",
        "Overview sentence.", "- a key point", "", "[ Prompt: 297.0 t/s | Generation: 34.2 t/s ]",
    ];

    // Joined (not a multi-line raw string): a raw string would inherit the
    // file's line endings, which differ between local checkouts and CI.
    private static readonly string RealisticStdout = string.Join("\n", RealisticLines);

    [Fact]
    public void BuildCommand_UsesSingleTurnNonInteractiveFlags()
    {
        var command = Summarizer.BuildCommand("llama-cli", "m.gguf", "prompt.txt", 8, 32768);
        Assert.Equal(ExpectedCommand, command);
    }

    [Fact]
    public void BuildCommand_Qwen4UsesLazyLoadingAndNonThinkingSampling()
    {
        var model = Models.LlamaModels.Single(m => m.Name.Contains("IQ4_XS", StringComparison.Ordinal));
        var command = Summarizer.BuildCommand("llama-cli", "m.gguf", "prompt.txt", 8, 32768, model);
        Assert.Equal(
        [
            "llama-cli", "-m", "m.gguf", "-f", "prompt.txt", "-st",
            "--no-display-prompt", "--no-warmup",
            "-c", "32768", "-n", "4096", "-ctk", "q8_0", "-ctv", "q8_0",
            "--load-mode", "mmap", "--lazy-mode", "on", "-ot", "per_layer_token_embd=CPU",
            "--reasoning", "off", "--top-p", "0.8", "--top-k", "20", "--min-p", "0.0",
            "--presence-penalty", "1.5", "--temp", "0.7", "-t", "8",
        ], command);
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
    public void BuildPrompt_UsesCustomInstructions()
    {
        var prompt = Summarizer.BuildPrompt("hello world", "  Focus on risks and owners.  ");

        Assert.StartsWith("/no_think\nFocus on risks and owners.\n\nTranscript:", prompt);
        Assert.DoesNotContain("Start with a short overview", prompt);
        Assert.Contains("hello world", prompt);
    }

    [Fact]
    public void BuildPrompt_BlankInstructionsUseTheDefault()
    {
        Assert.Contains(Summarizer.DefaultPrompt, Summarizer.BuildPrompt("hello world", "  \n"));
    }

    [Fact]
    public void BuildPrompt_DisablesTheQwen3ThinkingMode()
    {
        // the whole output budget must go to the summary, not a chain of thought
        Assert.StartsWith("/no_think\n", Summarizer.BuildPrompt("hello world"));
    }

    [Fact]
    public void ContextSizeFor_ShortPromptsGetTheBudgetPlusHeadroom()
    {
        // the output budget (4096) + headroom (512) does not fit the 4096 floor:
        // even an empty prompt needs the next power of two
        Assert.Equal(8192, Summarizer.ContextSizeFor("a short prompt"));
        Assert.Equal(8192, Summarizer.ContextSizeFor(string.Empty));
        // exactly the needed size stays put (7680/3 + 4096 + 512 = 7168 -> 8192)
        Assert.Equal(8192, Summarizer.ContextSizeFor(new string('a', 7680)));
    }

    [Fact]
    public void ContextSizeFor_GrowsToTheNextPowerOfTwo()
    {
        // 30000/3 + 4608 = 14608 -> 16384
        Assert.Equal(16384, Summarizer.ContextSizeFor(new string('a', 30000)));
        // 60000/3 + 4608 = 24608 -> 32768
        Assert.Equal(32768, Summarizer.ContextSizeFor(new string('a', 60000)));
    }

    [Fact]
    public void ContextSizeFor_CapsAtTheMaximum()
    {
        Assert.Equal(Summarizer.MaxContext, Summarizer.ContextSizeFor(new string('a', 500000)));
        // a full-length prompt (MaxTranscriptChars + instructions) fits the maximum
        var prompt = Summarizer.BuildPrompt(new string('a', Summarizer.MaxTranscriptChars));
        Assert.Equal(Summarizer.MaxContext, Summarizer.ContextSizeFor(prompt));
        // ... with the output budget: the transcript cap is sized so the two
        // never exceed the context (3 chars per token estimated)
        Assert.True(prompt.Length / 3 + Summarizer.MaxTokens + 512 <= Summarizer.MaxContext);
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
    public void ExtractSummary_TruncatedPromptEchoUsesTheTruncationLine()
    {
        // long prompts: llama-cli truncates the echoed prompt, so the marker is
        // missing from the output and the generation follows the truncation line
        var output = string.Join("\n", TruncatedPromptLines);
        Assert.Equal("Overview sentence.\n- a key point", Summarizer.ExtractSummary(output));
    }

    [Fact]
    public void ExtractSummary_TruncatedPromptEchoWithoutTimingLine()
    {
        var output = "banner\n> prompt ... (truncated)\njust the summary";
        Assert.Equal("just the summary", Summarizer.ExtractSummary(output));
    }

    [Fact]
    public void ExtractSummary_MarkerWinsOverTruncationLine()
    {
        var output = "banner\n> prompt ... (truncated)\n" + Summarizer.Marker + "\nthe summary";
        Assert.Equal("the summary", Summarizer.ExtractSummary(output));
    }

    [Theory]
    [InlineData("banner only", null)]
    [InlineData("banner\n> prompt TRANSCRIPT>>>", "")]
    [InlineData("banner\n> prompt TRANSCRIPT>>>\n  \n Hel", "Hel")]
    [InlineData("banner\n> prompt TRANSCRIPT>>>\nHello\n[ Prompt: 1.0 t/s | Generation: 1.0 t/s ]", "Hello")]
    [InlineData("banner\n> prompt ... (truncated)\n  Overview\n[ Prompt: 1.0 t/s ]", "Overview")]
    public void ExtractLiveAfterMarker_ReadsAnIncompleteStream(string output, string? expected)
    {
        Assert.Equal(expected, Summarizer.ExtractLiveAfterMarker(output, Summarizer.Marker));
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
            "llama", "m.gguf", transcriptPath, outPath, runner, milestones.Add, 4, promptDir: promptDir, cancellationToken: CancellationToken.None);

        Assert.Equal(outPath, path);
        Assert.Equal("Overview sentence.\n- a key point\n", File.ReadAllText(outPath));
        Assert.Contains("hello world", seenPrompt);
        Assert.Contains("summarizing ...", milestones);
        // the scratch prompt file is cleaned up
        Assert.Empty(Directory.GetFiles(promptDir));
    }

    [Fact]
    public void Summarize_WithLogLineStreamsBothStreams()
    {
        using var dir = new TempDir();
        var transcriptPath = dir.CreateFile("transcript.txt", "hello world");
        var outPath = Path.Combine(dir.Path, "summary.md");
        var promptDir = Path.Combine(dir.Path, "prompts");
        var logLines = new List<string>();
        string[]? command = null;
        var streaming = (ProcessRunner.StreamingRunner)((cmd, timeoutMs, onStdoutLine, onStderrLine, _) =>
        {
            command = cmd;
            onStdoutLine!("generated text line");
            onStderrLine!("llama banner line");
            return (0, RealisticStdout, "llama banner line");
        });

        var path = Summarizer.Summarize(
            "llama", "m.gguf", transcriptPath, outPath, (_, _, _) => (0, ""),
            _ => { }, 4, promptDir: promptDir,
            onLogLine: logLines.Add, streaming: streaming, cancellationToken: CancellationToken.None);

        Assert.Equal(outPath, path);
        Assert.Equal("Overview sentence.\n- a key point\n", File.ReadAllText(outPath));
        Assert.Equal(ExpectedLogLines, logLines);
        // the context is computed from the prompt (a short one gets the output
        // budget plus headroom: 4096 + 512 -> 8192)
        Assert.Equal("8192", command![Array.IndexOf(command, "-c") + 1]);
    }

    [Fact]
    public void Summarize_WithLogLineSurfacesFailures()
    {
        using var dir = new TempDir();
        var exc = Assert.Throws<ProcessingException>(() =>
            Summarizer.Summarize(
                "llama", "m.gguf", dir.CreateFile("t.txt", "x"), Path.Combine(dir.Path, "s.md"),
                (_, _, _) => (0, ""), _ => { }, 1, promptDir: dir.Path,
                onLogLine: _ => { },
                streaming: (_, _, _, _, _) => (3, "model error", ""), cancellationToken: CancellationToken.None));
        Assert.Contains("llama failed (exit code 3)", exc.Message);
        Assert.Contains("model error", exc.Message);
    }

    [Fact]
    public void Summarize_WithLogLineUsesTheDefaultStreamingSeam()
    {
        using var dir = new TempDir();
        var exc = Assert.Throws<ProcessingException>(() =>
            Summarizer.Summarize(
                "definitely-not-a-real-binary", "m.gguf", dir.CreateFile("t.txt", "x"),
                Path.Combine(dir.Path, "s.md"),
                (_, _, _) => (0, ""), _ => { }, 1, promptDir: dir.Path,
                onLogLine: _ => { }, cancellationToken: CancellationToken.None));
        Assert.Contains("llama failed (exit code 1)", exc.Message);
    }

    [Fact]
    public void Summarize_WithLiveOutputWritesEveryTokenWithoutWaitingForANewline()
    {
        using var dir = new TempDir();
        var transcriptPath = dir.CreateFile("transcript.txt", "hello world");
        var outPath = Path.Combine(dir.Path, "summary.md");
        var snapshots = new List<string>();
        var logs = new List<string>();
        const string prefix = "banner\n> prompt with TRANSCRIPT>>>";
        const string timing = "[ Prompt: 1.0 t/s | Generation: 1.0 t/s ]";

        var path = Summarizer.Summarize(
            "llama", "m.gguf", transcriptPath, outPath,
            (_, _, _) => throw new InvalidOperationException("plain runner must not run"),
            _ => { }, 4, promptDir: dir.Path,
            onLogLine: logs.Add,
            onOutput: snapshots.Add,
            chunkStreaming: (_, _, chunk, stderr, _) =>
            {
                chunk!("banner\n> prompt with TRANS"); // no complete marker yet: no preview
                chunk!("CRIPT>>>");
                chunk("\n  "); // leading whitespace stays out of the preview
                chunk("\t"); // another whitespace-only token leaves the snapshot unchanged
                chunk("Hel");
                Assert.Equal("Hel", File.ReadAllText(outPath));
                chunk("lo"); // same line: a line-based runner would not deliver this token yet
                chunk(" world\n" + timing);
                stderr!("model loaded");
                return (0, prefix + "\n  Hello world\n" + timing, "model loaded");
            },
            cancellationToken: CancellationToken.None);

        Assert.Equal(outPath, path);
        Assert.Equal(["Hel", "Hello", "Hello world"], snapshots);
        Assert.Equal(["model loaded"], logs);
        Assert.Equal("Hello world\n", File.ReadAllText(outPath));
        Assert.Empty(Directory.GetFiles(dir.Path, "summary-*.txt"));
    }

    [Fact]
    public void Summarize_FailureDeletesThePartialLiveSummary()
    {
        using var dir = new TempDir();
        var outPath = Path.Combine(dir.Path, "summary.md");
        const string stdout = "banner\n> prompt TRANSCRIPT>>>\nincomplete";

        var exc = Assert.Throws<ProcessingException>(() => Summarizer.Summarize(
            "llama", "m.gguf", dir.CreateFile("transcript.txt", "hello"), outPath,
            (_, _, _) => throw new InvalidOperationException("plain runner must not run"),
            _ => { }, 4, promptDir: dir.Path,
            onOutput: _ => { },
            chunkStreaming: (_, _, chunk, _, _) =>
            {
                chunk!(stdout);
                Assert.True(File.Exists(outPath));
                return (3, stdout, "out of memory");
            },
            cancellationToken: CancellationToken.None));

        Assert.Contains("llama failed (exit code 3)", exc.Message);
        Assert.False(File.Exists(outPath));
    }

    [Fact]
    public void Summarize_WithLiveOutputUsesTheDefaultChunkStreamingSeam()
    {
        using var dir = new TempDir();
        var exc = Assert.Throws<ProcessingException>(() => Summarizer.Summarize(
            "definitely-not-a-real-binary", "m.gguf", dir.CreateFile("transcript.txt", "hello"),
            Path.Combine(dir.Path, "summary.md"),
            (_, _, _) => throw new InvalidOperationException("plain runner must not run"),
            _ => { }, 4, promptDir: dir.Path,
            onOutput: _ => { }, cancellationToken: CancellationToken.None));

        Assert.Contains("llama failed (exit code 1)", exc.Message);
    }

    [Fact]
    public void Summarize_GpuMemoryFailureRetriesOnCpuWithoutDownloadingAnotherModel()
    {
        using var dir = new TempDir();
        var commands = new List<string[]>();
        var milestones = new List<string>();
        var path = Summarizer.Summarize(
            "llama", "m.gguf", dir.CreateFile("transcript.txt", "hello"),
            Path.Combine(dir.Path, "summary.md"),
            (command, _, _) =>
            {
                commands.Add(command);
                return commands.Count == 1
                    ? (1, "ggml_vulkan: vk::Device::allocateMemory: ErrorOutOfDeviceMemory")
                    : (0, RealisticStdout);
            },
            milestones.Add, 4, promptDir: dir.Path, cancellationToken: CancellationToken.None);

        Assert.Equal(2, commands.Count);
        Assert.DoesNotContain("-ngl", commands[0]);
        Assert.Equal("0", commands[1][Array.IndexOf(commands[1], "-ngl") + 1]);
        Assert.Contains(milestones, line => line.Contains("retrying on the CPU", StringComparison.Ordinal));
        Assert.Equal("Overview sentence.\n- a key point\n", File.ReadAllText(path));
    }

    [Fact]
    public void Summarize_LiveGpuMemoryFailureClearsPartialOutputAndRetriesOnCpu()
    {
        using var dir = new TempDir();
        var attempts = 0;
        var snapshots = new List<string>();
        var outPath = Path.Combine(dir.Path, "summary.md");
        var path = Summarizer.Summarize(
            "llama", "m.gguf", dir.CreateFile("transcript.txt", "hello"), outPath,
            (_, _, _) => throw new InvalidOperationException("plain runner must not run"),
            _ => { }, 4, promptDir: dir.Path,
            onOutput: snapshots.Add,
            chunkStreaming: (_, _, chunk, _, _) =>
            {
                attempts++;
                if (attempts == 1)
                {
                    var partial = "banner\nTRANSCRIPT>>>\npartial";
                    chunk!(partial);
                    return (1, partial + "\nfailed to allocate Vulkan0 buffer", "");
                }

                chunk!(RealisticStdout);
                return (0, RealisticStdout, "");
            },
            cancellationToken: CancellationToken.None);

        Assert.Equal(2, attempts);
        Assert.Equal(["partial", "", "Overview sentence.\n- a key point\n"], snapshots);
        Assert.Equal("Overview sentence.\n- a key point\n", File.ReadAllText(path));
    }

    [Fact]
    public void Summarize_LoggedGpuMemoryFailureRetriesOnCpu()
    {
        using var dir = new TempDir();
        var commands = new List<string[]>();
        var path = Summarizer.Summarize(
            "llama", "m.gguf", dir.CreateFile("transcript.txt", "hello"),
            Path.Combine(dir.Path, "summary.md"),
            (_, _, _) => throw new InvalidOperationException("plain runner must not run"),
            _ => { }, 4, promptDir: dir.Path,
            onLogLine: _ => { },
            streaming: (command, _, _, _, _) =>
            {
                commands.Add(command);
                return commands.Count == 1
                    ? (1, "unable to allocate CUDA0 buffer", "")
                    : (0, RealisticStdout, "");
            },
            cancellationToken: CancellationToken.None);

        Assert.Equal(2, commands.Count);
        Assert.Contains("-ngl", commands[1]);
        Assert.Equal("Overview sentence.\n- a key point\n", File.ReadAllText(path));
    }

    [Fact]
    public void Summarize_EmptyTranscriptThrows()
    {
        using var dir = new TempDir();
        var transcriptPath = dir.CreateFile("transcript.txt", "   \n  ");
        var exc = Assert.Throws<ProcessingException>(() =>
            Summarizer.Summarize(
                "llama", "m.gguf", transcriptPath, Path.Combine(dir.Path, "s.md"),
                (_, _, _) => (0, ""), _ => { }, 1, promptDir: dir.Path, cancellationToken: CancellationToken.None));
        Assert.Contains("the transcript is empty", exc.Message);
    }

    [Fact]
    public void Summarize_NonZeroExitThrowsWithTail()
    {
        using var dir = new TempDir();
        var exc = Assert.Throws<ProcessingException>(() =>
            Summarizer.Summarize(
                "llama", "m.gguf", dir.CreateFile("t.txt", "x"), Path.Combine(dir.Path, "s.md"),
                (_, _, _) => (3, "model error"), _ => { }, 1, promptDir: dir.Path, cancellationToken: CancellationToken.None));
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
                (_, _, _) => (0, "only a banner"), _ => { }, 1, promptDir: dir.Path, cancellationToken: CancellationToken.None));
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
                (_, _, _) => (0, output), _ => { }, 1, promptDir: dir.Path, cancellationToken: CancellationToken.None));
        Assert.Contains("produced no summary", exc.Message);
        Assert.False(File.Exists(Path.Combine(dir.Path, "s.md")));
    }
}
