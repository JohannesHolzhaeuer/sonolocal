using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class TranscriptCorrectorTests
{
    private static readonly string[] ExpectedCommand =
    [
        "llama-cli", "-m", "m.gguf", "-f", "prompt.txt", "-st",
        "--no-display-prompt", "--no-warmup",
        "-c", "32768", "-n", "16384",
        "-ctk", "q8_0", "-ctv", "q8_0",
        "--temp", "0.1", "-t", "8",
    ];
    private static readonly string[] ExpectedLogLines = ["generated text line", "llama banner line"];
    private static readonly string[] RealisticLines =
    [
        "", "", "Loading model...", "", "██ ██", "build      : b12681-d141011c2", "model      : m.gguf", "",
        "> /no_think", "Correct the spelling of the transcript below.", "<<TRANSCRIPT", "helo wrld", "CORRECTION>>>",
        "hello world", "", "[ Prompt: 297.0 t/s | Generation: 34.2 t/s ]",
    ];

    // Joined (not a multi-line raw string): a raw string would inherit the
    // file's line endings, which differ between local checkouts and CI.
    private static readonly string RealisticStdout = string.Join("\n", RealisticLines);

    [Fact]
    public void BuildCommand_UsesSingleTurnNonInteractiveFlags()
    {
        var command = TranscriptCorrector.BuildCommand("llama-cli", "m.gguf", "prompt.txt", 8, 32768);
        Assert.Equal(ExpectedCommand, command);
    }

    [Fact]
    public void BuildCommand_Qwen4UsesLazyLoadingAndNoReasoning()
    {
        var model = Models.LlamaModels.Single(m => m.Name.Contains("IQ4_XS", StringComparison.Ordinal));
        var command = TranscriptCorrector.BuildCommand("llama-cli", "m.gguf", "prompt.txt", 8, 32768, model);
        Assert.Equal(
        [
            "llama-cli", "-m", "m.gguf", "-f", "prompt.txt", "-st",
            "--no-display-prompt", "--no-warmup", "-c", "32768", "-n", "16384",
            "-ctk", "q8_0", "-ctv", "q8_0", "--load-mode", "mmap", "--lazy-mode", "on",
            "-ot", "per_layer_token_embd=CPU", "--reasoning", "off", "--temp", "0.1", "-t", "8",
        ], command);
    }

    [Fact]
    public void BuildPrompt_ContainsTheTranscriptAndEndsAtTheMarker()
    {
        var prompt = TranscriptCorrector.BuildPrompt("  hello world  ", null);
        Assert.Contains("hello world", prompt);
        Assert.EndsWith(TranscriptCorrector.Marker + "\n", prompt);
        Assert.StartsWith("/no_think\n", prompt);
        Assert.Contains("Speaker 1:", prompt); // the speaker labels must stay
    }

    [Fact]
    public void BuildPrompt_WithADictionaryRequiresTheExactSpelling()
    {
        var prompt = TranscriptCorrector.BuildPrompt("hello world", "Osteochondrom, pain therapy");
        Assert.Contains(
            "- These terms must appear with exactly this spelling: Osteochondrom, pain therapy.", prompt);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void BuildPrompt_WithoutADictionaryHasNoDictionaryLine(string? dictionary)
    {
        Assert.DoesNotContain("exactly this spelling", TranscriptCorrector.BuildPrompt("hello world", dictionary));
    }

    [Fact]
    public void BuildPrompt_TruncatesVeryLongTranscripts()
    {
        var longText = new string('a', TranscriptCorrector.MaxTranscriptChars + 100);
        var prompt = TranscriptCorrector.BuildPrompt(longText, null);
        Assert.Contains("[... transcript truncated ...]", prompt);
        Assert.DoesNotContain(new string('a', TranscriptCorrector.MaxTranscriptChars + 100), prompt);
        // the transcript is cut to MaxTranscriptChars; the instructions add a fixed prefix
        Assert.True(prompt.Length <= TranscriptCorrector.MaxTranscriptChars + 1000);
    }

    [Fact]
    public void ContextSizeFor_FloorsAtTheMinimumForShortPrompts()
    {
        Assert.Equal(TranscriptCorrector.MinContext, TranscriptCorrector.ContextSizeFor("a short prompt"));
        // exactly the needed size stays put (5376/3 x 2 + 512 = 4096)
        Assert.Equal(4096, TranscriptCorrector.ContextSizeFor(new string('a', 5376)));
    }

    [Fact]
    public void ContextSizeFor_GrowsToTheNextPowerOfTwo()
    {
        // the output is as long as the prompt, so the context doubles the estimate
        // 10000/3 x 2 + 512 = 7178 -> 8192
        Assert.Equal(8192, TranscriptCorrector.ContextSizeFor(new string('a', 10000)));
        // 20000/3 x 2 + 512 = 13844 -> 16384
        Assert.Equal(16384, TranscriptCorrector.ContextSizeFor(new string('a', 20000)));
    }

    [Fact]
    public void ContextSizeFor_CapsAtTheMaximum()
    {
        Assert.Equal(TranscriptCorrector.MaxContext, TranscriptCorrector.ContextSizeFor(new string('a', 500000)));
        // a full-length prompt (MaxTranscriptChars + instructions) fits the maximum
        var prompt = TranscriptCorrector.BuildPrompt(new string('a', TranscriptCorrector.MaxTranscriptChars), null);
        Assert.Equal(TranscriptCorrector.MaxContext, TranscriptCorrector.ContextSizeFor(prompt));
    }

    [Fact]
    public void Correct_WritesTheExtractedCorrection()
    {
        using var dir = new TempDir();
        var transcriptPath = dir.CreateFile("transcript.txt", "helo wrld");
        var outPath = Path.Combine(dir.Path, "transcript.corrected.txt");
        var promptDir = Path.Combine(dir.Path, "prompts");
        var seenPrompt = "";
        var runner = (SystemDetector.Runner)((cmd, _, _) =>
        {
            var promptFile = cmd[Array.IndexOf(cmd, "-f") + 1];
            seenPrompt = File.ReadAllText(promptFile);
            return (0, RealisticStdout);
        });
        var milestones = new List<string>();

        var path = TranscriptCorrector.Correct(
            "llama", "m.gguf", transcriptPath, null, outPath, runner, milestones.Add, 4, promptDir: promptDir, cancellationToken: CancellationToken.None);

        Assert.Equal(outPath, path);
        Assert.Equal("hello world\n", File.ReadAllText(outPath));
        Assert.Contains("helo wrld", seenPrompt);
        Assert.Contains("correcting the transcript's spelling ...", milestones);
        // the scratch prompt file is cleaned up
        Assert.Empty(Directory.GetFiles(promptDir));
    }

    [Fact]
    public void Correct_PassesTheDictionaryIntoThePrompt()
    {
        using var dir = new TempDir();
        var promptDir = Path.Combine(dir.Path, "prompts");
        var seenPrompt = "";
        var runner = (SystemDetector.Runner)((cmd, _, _) =>
        {
            seenPrompt = File.ReadAllText(cmd[Array.IndexOf(cmd, "-f") + 1]);
            return (0, RealisticStdout);
        });

        TranscriptCorrector.Correct(
            "llama", "m.gguf", dir.CreateFile("t.txt", "x"), "Osteochondrom",
            Path.Combine(dir.Path, "o.txt"), runner, _ => { }, 4, promptDir: promptDir, cancellationToken: CancellationToken.None);

        Assert.Contains("exactly this spelling: Osteochondrom", seenPrompt);
    }

    [Theory]
    [InlineData("hello world", "hello world")] // no echo
    [InlineData("  \n<<TRANSCRIPT\nhello world", "hello world")] // the echoed line, Windows or Unix line breaks
    [InlineData("<<TRANSCRIPT\r\nhello world", "hello world")]
    [InlineData("<<TRANSCRIPT hello world", "hello world")] // no line break after the echo
    [InlineData("<<TRANSCRIPT", "")] // the echo alone is nothing generated yet
    [InlineData("<<TRAN", "")] // the echo is still being written
    [InlineData("<", "")]
    [InlineData("", "")]
    public void StripEcho_DropsAnEchoedTranscriptLine(string generated, string expected)
    {
        Assert.Equal(expected, TranscriptCorrector.StripEcho(generated));
    }

    [Fact]
    public void Correct_DropsTheTranscriptLineTheModelEchoes()
    {
        using var dir = new TempDir();
        var outPath = Path.Combine(dir.Path, "o.txt");
        var previews = new List<string>();
        var echoed = RealisticStdout.Replace("hello world", "<<TRANSCRIPT\nhello world", StringComparison.Ordinal);

        TranscriptCorrector.Correct(
            "llama", "m.gguf", dir.CreateFile("transcript.txt", "helo wrld"), null, outPath,
            (_, _, _) => throw new InvalidOperationException("plain runner must not run"), _ => { }, 4, promptDir: dir.Path,
            chunkStreaming: (_, _, onStdoutChunk, _, _) =>
            {
                onStdoutChunk!("banner\n> prompt with CORRECTION>>>");
                onStdoutChunk!("<<TR");
                onStdoutChunk!("ANSCRIPT\nhello");
                onStdoutChunk!(" world");
                return (0, echoed, "");
            },
            onOutput: previews.Add, cancellationToken: CancellationToken.None);

        Assert.Equal("hello world\n", File.ReadAllText(outPath));
        // the echo is being written: nothing generated yet; then the corrected text
        Assert.Equal(["", "", "hello", "hello world"], previews);
    }

    [Fact]
    public void Correct_WithLogLineStreamsBothStreams()
    {
        using var dir = new TempDir();
        var outPath = Path.Combine(dir.Path, "o.txt");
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

        var path = TranscriptCorrector.Correct(
            "llama", "m.gguf", dir.CreateFile("transcript.txt", "helo wrld"), null, outPath,
            (_, _, _) => (0, ""), _ => { }, 4, promptDir: promptDir,
            onLogLine: logLines.Add, streaming: streaming, cancellationToken: CancellationToken.None);

        Assert.Equal(outPath, path);
        Assert.Equal("hello world\n", File.ReadAllText(outPath));
        Assert.Equal(ExpectedLogLines, logLines);
        // the context is computed from the prompt (a short one stays at the floor)
        Assert.Equal(TranscriptCorrector.MinContext.ToString(System.Globalization.CultureInfo.InvariantCulture), command![Array.IndexOf(command, "-c") + 1]);
    }

    [Fact]
    public void Correct_WithLogLineUsesTheDefaultStreamingSeam()
    {
        using var dir = new TempDir();
        var exc = Assert.Throws<ProcessingException>(() =>
            TranscriptCorrector.Correct(
                "definitely-not-a-real-binary", "m.gguf", dir.CreateFile("t.txt", "x"), null,
                Path.Combine(dir.Path, "o.txt"),
                (_, _, _) => (0, ""), _ => { }, 1, promptDir: dir.Path,
                onLogLine: _ => { }, cancellationToken: CancellationToken.None));
        Assert.Contains("llama failed (exit code 1)", exc.Message);
    }

    [Fact]
    public void Correct_WithLogLineSurfacesFailures()
    {
        using var dir = new TempDir();
        var exc = Assert.Throws<ProcessingException>(() =>
            TranscriptCorrector.Correct(
                "llama", "m.gguf", dir.CreateFile("t.txt", "x"), null, Path.Combine(dir.Path, "o.txt"),
                (_, _, _) => (0, ""), _ => { }, 1, promptDir: dir.Path,
                onLogLine: _ => { },
                streaming: (_, _, _, _, _) => (3, "model error", ""), cancellationToken: CancellationToken.None));
        Assert.Contains("llama failed (exit code 3)", exc.Message);
        Assert.Contains("model error", exc.Message);
    }

    [Fact]
    public void Correct_GpuMemoryFailureRetriesSpellingCorrectionOnCpu()
    {
        using var dir = new TempDir();
        var commands = new List<string[]>();
        var outPath = Path.Combine(dir.Path, "o.txt");

        var path = TranscriptCorrector.Correct(
            "llama", "m.gguf", dir.CreateFile("t.txt", "helo wrld"), null, outPath,
            (_, _, _) => throw new InvalidOperationException("plain runner must not run"),
            _ => { }, 4, promptDir: dir.Path,
            onLogLine: _ => { },
            streaming: (command, _, _, _, _) =>
            {
                commands.Add(command);
                return commands.Count == 1
                    ? (1, "ggml_backend_buft_alloc_buffer_n_default: failed to allocate Vulkan0 buffer", "")
                    : (0, RealisticStdout, "");
            },
            cancellationToken: CancellationToken.None);

        Assert.Equal(2, commands.Count);
        Assert.Equal("0", commands[1][Array.IndexOf(commands[1], "-ngl") + 1]);
        Assert.Equal("hello world\n", File.ReadAllText(path));
    }

    [Fact]
    public void Correct_EmptyTranscriptThrows()
    {
        using var dir = new TempDir();
        var transcriptPath = dir.CreateFile("transcript.txt", "   \n  ");
        var exc = Assert.Throws<ProcessingException>(() =>
            TranscriptCorrector.Correct(
                "llama", "m.gguf", transcriptPath, null, Path.Combine(dir.Path, "o.txt"),
                (_, _, _) => (0, ""), _ => { }, 1, promptDir: dir.Path, cancellationToken: CancellationToken.None));
        Assert.Contains("the transcript is empty; nothing to correct", exc.Message);
    }

    [Fact]
    public void Correct_NoExtractableOutputThrows()
    {
        using var dir = new TempDir();
        // the echoed prompt (and thus the marker) is missing from the output
        var exc = Assert.Throws<ProcessingException>(() =>
            TranscriptCorrector.Correct(
                "llama", "m.gguf", dir.CreateFile("t.txt", "x"), null, Path.Combine(dir.Path, "o.txt"),
                (_, _, _) => (0, "only a banner"), _ => { }, 1, promptDir: dir.Path, cancellationToken: CancellationToken.None));
        Assert.Contains("could not locate the model output", exc.Message);
        Assert.False(File.Exists(Path.Combine(dir.Path, "o.txt")));
    }

    [Fact]
    public void Correct_EmptyGenerationThrows()
    {
        using var dir = new TempDir();
        var output = "> prompt " + TranscriptCorrector.Marker + "\n   \n[ Prompt: 1.0 t/s | Generation: 1.0 t/s ]";
        var exc = Assert.Throws<ProcessingException>(() =>
            TranscriptCorrector.Correct(
                "llama", "m.gguf", dir.CreateFile("t.txt", "x"), null, Path.Combine(dir.Path, "o.txt"),
                (_, _, _) => (0, output), _ => { }, 1, promptDir: dir.Path, cancellationToken: CancellationToken.None));
        Assert.Contains("produced no corrected transcript", exc.Message);
        Assert.False(File.Exists(Path.Combine(dir.Path, "o.txt")));
    }

    [Fact]
    public void Correct_NonZeroExitThrowsWithTail()
    {
        using var dir = new TempDir();
        var exc = Assert.Throws<ProcessingException>(() =>
            TranscriptCorrector.Correct(
                "llama", "m.gguf", dir.CreateFile("t.txt", "x"), null, Path.Combine(dir.Path, "o.txt"),
                (_, _, _) => (3, "model error"), _ => { }, 1, promptDir: dir.Path, cancellationToken: CancellationToken.None));
        Assert.Contains("llama failed (exit code 3)", exc.Message);
        Assert.Contains("model error", exc.Message);
    }

    // -- progress ------------------------------------------------------------------

    [Fact]
    public void PromptTranscript_TrimsAndClips()
    {
        Assert.Equal("hello", TranscriptCorrector.PromptTranscript("  hello  "));
        var longText = new string('a', TranscriptCorrector.MaxTranscriptChars + 100);
        Assert.Equal(
            longText[..TranscriptCorrector.MaxTranscriptChars] + "\n[... transcript truncated ...]",
            TranscriptCorrector.PromptTranscript(longText));
    }

    [Fact]
    public void Correct_ReportsTheProgressOfTheGeneratedCharacters()
    {
        using var dir = new TempDir();
        var outPath = Path.Combine(dir.Path, "o.txt");
        var percents = new List<int>();
        string[]? command = null;
        var path = TranscriptCorrector.Correct(
            "llama", "m.gguf", dir.CreateFile("transcript.txt", "helo wrld"), null, outPath,
            (_, _, _) => throw new InvalidOperationException("plain runner must not run"),
            _ => { }, 4, promptDir: dir.Path,
            streaming: (_, _, _, _, _) => (0, "", ""),
            chunkStreaming: (cmd, _, onStdoutChunk, _, _) =>
            {
                command = cmd;
                onStdoutChunk!("Loading model...\n"); // before the marker: no callback yet
                onStdoutChunk!("> prompt\n<<TRANSCRIPT\nhelo wrld\nCORRECTION>>>");
                onStdoutChunk!("hello");
                onStdoutChunk!(" world and much more corrected text to run past the end");
                return (0, "Loading model...\n> prompt\n<<TRANSCRIPT\nhelo wrld\nCORRECTION>>>hello world and much more corrected text to run past the end\n[ Prompt: 1.0 t/s | Generation: 1.0 t/s ]", "");
            },
            onProgress: percents.Add, cancellationToken: CancellationToken.None);

        Assert.Equal(outPath, path);
        // "helo wrld" is 9 characters: the marker alone is 0 %, "hello" is
        // 5/9, then the cap holds the estimate at 99 until the run is done
        Assert.Equal([0, 55, 99, 100], percents);
        Assert.Equal("hello world and much more corrected text to run past the end\n", File.ReadAllText(outPath));
    }

    [Fact]
    public void Correct_DoesNotRepeatTheSamePercent()
    {
        using var dir = new TempDir();
        var percents = new List<int>();
        // 1000 characters of transcript: the first generated chunks stay at 0 %
        TranscriptCorrector.Correct(
            "llama", "m.gguf", dir.CreateFile("t.txt", new string('a', 1000)), null,
            Path.Combine(dir.Path, "o.txt"),
            (_, _, _) => (0, ""), _ => { }, 4, promptDir: dir.Path,
            chunkStreaming: (cmd, _, onStdoutChunk, _, _) =>
            {
                onStdoutChunk!("> prompt\n<<TRANSCRIPT\n" + new string('a', 1000) + "\nCORRECTION>>>");
                onStdoutChunk!("hello");
                onStdoutChunk!(" wo"); // still 0 %: not reported again
                return (0, "> prompt\n<<TRANSCRIPT\n" + new string('a', 1000) + "\nCORRECTION>>>hello wo\n[ Prompt: 1.0 t/s | Generation: 1.0 t/s ]", "");
            },
            onProgress: percents.Add, cancellationToken: CancellationToken.None);

        // the repeated 0 % is suppressed; the successful run reports 100
        Assert.Equal([0, 100], percents);
    }

    [Fact]
    public void LivePreview_ShowsTheCorrectedPartAndTheRestOfTheInput()
    {
        // the generated text replaces the input from the start; what it has
        // not reached yet follows unchanged
        Assert.Equal(("hell wrld", 4), TranscriptCorrector.LivePreview("helo wrld", "hell"));
        Assert.Equal(("hello wld", 7), TranscriptCorrector.LivePreview("helo wrld", "hello w"));
        // the finished part reaches the end: nothing of the input is left
        Assert.Equal(("hello world", 9), TranscriptCorrector.LivePreview("helo wrld", "hello world"));
        // a generation past the input's length (the model rambles) is shown as is
        Assert.Equal(("hello world and more", 9), TranscriptCorrector.LivePreview("helo wrld", "hello world and more"));
        // nothing generated yet: the input, nothing finished
        Assert.Equal(("helo wrld", 0), TranscriptCorrector.LivePreview("helo wrld", ""));
    }

    [Fact]
    public void Corrections_FindsTheChangedWordsInOrder()
    {
        // the model re-emits the input's words: where they stop matching,
        // the changed words are the errors found
        Assert.Equal(
            [new SpellingCorrection("Tset", "Test")],
            TranscriptCorrector.Corrections("das ist ein Tset", "das ist ein Test", complete: true));
        Assert.Equal(
            [new SpellingCorrection("Tset", "Test"), new SpellingCorrection("Tset", "Text")],
            TranscriptCorrector.Corrections("Tset eins und Tset zwei", "Test eins und Text zwei", complete: true));
        Assert.Equal(
            [new SpellingCorrection("helo", "hello"), new SpellingCorrection("wrld", "world")],
            TranscriptCorrector.Corrections("helo wrld", "hello world", complete: true));
        // an error's sides: the transcript's text and its correction
        var error = TranscriptCorrector.Corrections("helo wrld", "hello world", complete: true)[0];
        Assert.Equal(("helo", "hello"), (error.Original, error.Corrected));
    }

    [Fact]
    public void Corrections_IgnoresWhitespaceAndMatchingText()
    {
        // whitespace is not part of the words: re-wrapped text is no error
        Assert.Empty(TranscriptCorrector.Corrections("a  b\n\nc", "a b c", complete: true));
        Assert.Empty(TranscriptCorrector.Corrections("same text", "same text", complete: false));
        Assert.Empty(TranscriptCorrector.Corrections("", "", complete: true));
    }

    [Fact]
    public void Corrections_ReportsAnInsertedAndARemovedWord()
    {
        // an inserted word: nothing in the input stands against it
        Assert.Equal(
            [new SpellingCorrection("", "big")],
            TranscriptCorrector.Corrections("the cat sat", "the big cat sat", complete: true));
        // a removed word: nothing corrected stands against it
        Assert.Equal(
            [new SpellingCorrection("big", "")],
            TranscriptCorrector.Corrections("the big cat sat", "the cat sat", complete: true));
    }

    [Fact]
    public void Corrections_JoinsSplitAndMergedWordsIntoOneError()
    {
        // split: two words of the input against one corrected word
        Assert.Equal(
            [new SpellingCorrection("zu rück", "zurück")],
            TranscriptCorrector.Corrections("komme zu rück morgen", "komme zurück morgen", complete: true));
        // merged: one word of the input against two corrected words
        Assert.Equal(
            [new SpellingCorrection("zurück", "zu rück")],
            TranscriptCorrector.Corrections("komme zurück morgen", "komme zu rück morgen", complete: true));
        // replaced: two against one
        Assert.Equal(
            [new SpellingCorrection("b c", "x")],
            TranscriptCorrector.Corrections("a b c d", "a x d", complete: true));
    }

    [Fact]
    public void Corrections_WaitsForTheWordAfterAnErrorWhileTheCorrectionWrites()
    {
        // the changed word is the last one generated: it may still be
        // growing ("definite" of "definitely"), so it is no error yet
        Assert.Empty(TranscriptCorrector.Corrections("I definately agree", "I definite", complete: false));
        Assert.Empty(TranscriptCorrector.Corrections("I definately agree", "I definitely", complete: false));
        // the next word resyncs the texts: the error is found
        Assert.Equal(
            [new SpellingCorrection("definately", "definitely")],
            TranscriptCorrector.Corrections("I definately agree", "I definitely agree", complete: false));
        // the completed correction reports the error at its end
        Assert.Equal(
            [new SpellingCorrection("definately", "definitely")],
            TranscriptCorrector.Corrections("I definately", "I definitely", complete: true));
    }

    [Fact]
    public void Corrections_KeepsAnErrorBeforeAMatchingEnd()
    {
        // the texts end after a match that follows the error: the error is
        // not the last word, it counts while the correction writes too
        Assert.Equal(
            [new SpellingCorrection("b", "x")],
            TranscriptCorrector.Corrections("a b c", "a x c", complete: false));
        Assert.Equal(
            [new SpellingCorrection("b", "x")],
            TranscriptCorrector.Corrections("a b c", "a x c", complete: true));
    }

    [Fact]
    public void Corrections_StopsWithTheShorterText()
    {
        // more corrected words than the input has: the rest is not compared
        Assert.Empty(TranscriptCorrector.Corrections("a b", "a b c d", complete: true));
        // an error at the input's last word against several corrected words
        Assert.Equal(
            [new SpellingCorrection("b", "x")],
            TranscriptCorrector.Corrections("a b", "a x y z", complete: true));
        // a longer input than corrected text: the uncorrected rest is no error
        Assert.Equal(
            [new SpellingCorrection("b", "x")],
            TranscriptCorrector.Corrections("a b c d e", "a x", complete: true));
    }

    [Fact]
    public void Corrections_WithoutAMatchAgainWithinTheLookaheadPairsTheWords()
    {
        // thirty words on either side share nothing: the lookahead finds no
        // pair to resync on, so the words are paired one by one
        var input = "start " + string.Join(' ', Enumerable.Range(1, 30).Select(n => $"in{n}"));
        var corrected = "start " + string.Join(' ', Enumerable.Range(1, 30).Select(n => $"out{n}"));
        var expected = Enumerable.Range(1, 30).Select(n => new SpellingCorrection($"in{n}", $"out{n}")).ToList();
        Assert.Equal(expected, TranscriptCorrector.Corrections(input, corrected, complete: true));
        // while writing, the last pair is the last generated word: it waits
        expected.RemoveAt(expected.Count - 1);
        Assert.Equal(expected, TranscriptCorrector.Corrections(input, corrected, complete: false));
    }

    [Fact]
    public void Correct_WithOutputStreamsTheCorrectedTextSoFar()
    {
        using var dir = new TempDir();
        var outPath = Path.Combine(dir.Path, "o.txt");
        var previews = new List<string>();
        var percents = new List<int>();
        var chunks = 0;
        TranscriptCorrector.Correct(
            "llama", "m.gguf", dir.CreateFile("transcript.txt", "helo wrld"), null, outPath,
            (_, _, _) => (0, ""), _ => { }, 4, promptDir: dir.Path,
            // only an output listener: the generation still streams as chunks
            chunkStreaming: (cmd, _, onStdoutChunk, _, _) =>
            {
                Assert.Equal("llama", cmd[0]);
                void Chunk(string text)
                {
                    chunks++;
                    onStdoutChunk!(text);
                }

                Chunk("banner\n> prompt with CORRECTION>>>");
                Chunk("\nhello");
                Chunk(" wo");
                return (0, RealisticStdout, "");
            },
            onProgress: percents.Add, onOutput: previews.Add, cancellationToken: CancellationToken.None);

        Assert.Equal(3, chunks);
        // the marker alone is an empty preview (nothing finished yet), then
        // the generated text grows with every chunk
        Assert.Equal(["", "hello", "hello wo"], previews);
        // 0, 5 and 8 of 9 characters generated, then the completed run
        Assert.Equal([0, 55, 88, 100], percents);
        Assert.Equal("hello world\n", File.ReadAllText(outPath));
    }

    [Fact]
    public void Correct_WithOutputOnlyStreamsTheCorrectedTextWithoutProgress()
    {
        using var dir = new TempDir();
        var previews = new List<string>();
        var path = TranscriptCorrector.Correct(
            "llama", "m.gguf", dir.CreateFile("transcript.txt", "helo wrld"), null,
            Path.Combine(dir.Path, "o.txt"),
            (_, _, _) => throw new InvalidOperationException("plain runner must not run"), _ => { }, 4, promptDir: dir.Path,
            chunkStreaming: (cmd, _, onStdoutChunk, _, _) =>
            {
                onStdoutChunk!("banner\n> prompt with CORRECTION>>>");
                onStdoutChunk!("\nhello");
                onStdoutChunk!(" world");
                return (0, RealisticStdout, "");
            },
            onOutput: previews.Add, cancellationToken: CancellationToken.None);

        Assert.Equal(["", "hello", "hello world"], previews);
        Assert.Equal("hello world\n", File.ReadAllText(path));
    }

    [Fact]
    public void Correct_GpuRetryRestartsTheProgress()
    {
        using var dir = new TempDir();
        var outPath = Path.Combine(dir.Path, "o.txt");
        var percents = new List<int>();
        var attempts = 0;
        var path = TranscriptCorrector.Correct(
            "llama", "m.gguf", dir.CreateFile("t.txt", "helo wrld"), null, outPath,
            (_, _, _) => throw new InvalidOperationException("plain runner must not run"),
            _ => { }, 4, promptDir: dir.Path,
            chunkStreaming: (cmd, _, onStdoutChunk, _, _) =>
            {
                attempts++;
                onStdoutChunk!("> prompt\n<<TRANSCRIPT\nhelo wrld\nCORRECTION>>>");
                return attempts == 1
                    ? (1, "> prompt\n<<TRANSCRIPT\nhelo wrld\nCORRECTION>>>\nggml_backend_buft_alloc_buffer_n_default: failed to allocate Vulkan0 buffer", "")
                    : (0, "> prompt\n<<TRANSCRIPT\nhelo wrld\nCORRECTION>>>hello world\n[ Prompt: 1.0 t/s | Generation: 1.0 t/s ]", "");
            },
            onProgress: percents.Add, cancellationToken: CancellationToken.None);

        Assert.Equal(outPath, path);
        // the GPU attempt reports the generated characters; the CPU retry
        // generates the text from scratch, so the bar restarts at zero
        Assert.Equal(2, attempts);
        Assert.Equal([0, 0, 0, 100], percents);
        Assert.Equal("hello world\n", File.ReadAllText(outPath));
    }

    [Fact]
    public void Correct_WithProgressUsesTheDefaultChunkSeam()
    {
        using var dir = new TempDir();
        var exc = Assert.Throws<ProcessingException>(() =>
            TranscriptCorrector.Correct(
                "definitely-not-a-real-binary", "m.gguf", dir.CreateFile("t.txt", "x"), null,
                Path.Combine(dir.Path, "o.txt"),
                (_, _, _) => (0, ""), _ => { }, 1, promptDir: dir.Path,
                onProgress: _ => { }, cancellationToken: CancellationToken.None));
        Assert.Contains("llama failed (exit code 1)", exc.Message);
    }
}
