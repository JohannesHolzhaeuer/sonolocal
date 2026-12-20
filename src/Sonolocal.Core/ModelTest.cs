using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Sonolocal.Core;

/// <summary>
/// The outcome of a model test (<see cref="ModelTest"/>): whether the tool
/// ran the model to its end, how long it took and what it printed.
/// </summary>
public sealed record ModelTestResult(bool Ok, double Seconds, string Detail)
{
    /// <summary>"ok in 3.4 s" or "failed after 12.0 s: ..." (the tail of the tool's output).</summary>
    public string Describe() =>
        Ok
            ? $"ok in {Seconds.ToString("0.0", CultureInfo.InvariantCulture)} s"
            : $"failed after {Seconds.ToString("0.0", CultureInfo.InvariantCulture)} s: {Detail}";
}

/// <summary>
/// Tests a local model where it will run: a short real run of the tool with
/// the model, so a selection is verified before a recording depends on it.
/// Whisper transcribes a few seconds of silence (it loads the model and
/// decodes the audio; nothing is expected in the transcript), llama answers
/// a one-line prompt with a few tokens. The processes run through the
/// injectable runner seam (no real tool in tests).
/// </summary>
public static class ModelTest
{
    /// <summary>How long a test run may take (a large model loads slowly on a CPU).</summary>
    public const int TimeoutMs = 10 * 60 * 1000;

    /// <summary>The length of the silent test audio in seconds (whisper's window is 30 s).</summary>
    public const int TestAudioSeconds = 2;

    /// <summary>The prompt of the llama test.</summary>
    public const string LlamaPrompt = "Say hello.";

    /// <summary>How many tokens the llama test generates.</summary>
    public const int LlamaTokens = 16;

    /// <summary>The context of the llama test (the prompt and the tokens fit easily).</summary>
    public const int LlamaContext = 512;

    /// <summary>The directory of the test's scratch files below the build area.</summary>
    public const string ScratchDir = "model-test";

    /// <summary>Where the test's scratch files (audio, prompt, outputs) go.</summary>
    public static string ScratchPath(string? buildArea = null) =>
        Path.Combine(buildArea ?? Provisioner.DefaultBuildArea(), ScratchDir);

    /// <summary>
    /// Writes <paramref name="seconds"/> of silence to <paramref name="path"/>
    /// as a 16 kHz mono 16-bit PCM WAV file (whisper's input format).
    /// </summary>
    public static void WriteSilenceWav(string path, int seconds)
    {
        var dataBytes = seconds * 16_000 * 2;
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write("RIFF"u8);
        writer.Write(36 + dataBytes);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16);
        writer.Write((ushort)1); // PCM
        writer.Write((ushort)1); // mono
        writer.Write(16_000); // samples per second
        writer.Write(32_000); // bytes per second
        writer.Write((ushort)2); // block align
        writer.Write((ushort)16); // bits per sample
        writer.Write("data"u8);
        writer.Write(dataBytes);
        writer.Write(new byte[dataBytes]);
    }

    /// <summary>
    /// The llama-cli command line of the test: the summarization's
    /// (<see cref="Summarizer.BuildCommand"/>) with a short prompt, a small
    /// context and only a few tokens to generate.
    /// </summary>
    public static string[] LlamaCommand(
        string llama, string model, string promptFile, int threads, ModelInfo? modelInfo, bool cpuOnly)
    {
        var inv = CultureInfo.InvariantCulture;
        var command = new List<string>
        {
            llama,
            "-m", model,
            "-f", promptFile,
            "-st", // single turn; with a predefined prompt this is non-interactive
            "--no-display-prompt",
            "--no-warmup",
            "-c", LlamaContext.ToString(inv),
            "-n", LlamaTokens.ToString(inv),
        };
        if (cpuOnly)
        {
            command.AddRange(["-ngl", "0"]);
        }

        LlamaRuntime.AddModelArguments(command, modelInfo);
        command.AddRange(["-t", threads.ToString(inv)]);
        return [.. command];
    }

    /// <summary>
    /// Runs whisper (<paramref name="whisper"/>, the whisper-cli path) on the
    /// model (<paramref name="model"/>, its file) with the silent test audio.
    /// </summary>
    /// <param name="onLogLine">Receives every line the tool prints while it runs (optional).</param>
    public static ModelTestResult TestWhisper(
        string whisper,
        string model,
        SystemDetector.Runner runner,
        int threads,
        string? scratchDir = null,
        Action<string>? onLogLine = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var scratch = scratchDir ?? ScratchPath();
        Directory.CreateDirectory(scratch);
        var audio = Path.Combine(scratch, "silence.wav");
        var baseName = Path.Combine(scratch, "silence");
        WriteSilenceWav(audio, TestAudioSeconds);
        var command = Transcriber.BuildCommand(whisper, model, audio, baseName, threads);
        return Run("whisper", command, runner, onLogLine);
    }

    /// <summary>
    /// Runs llama.cpp (<paramref name="llama"/>, the llama-cli path) on the
    /// model (<paramref name="model"/>, its file, described by <paramref
    /// name="modelInfo"/>) with the test prompt. Like the summarization, a
    /// run that fails for lack of GPU memory is repeated on the CPU.
    /// </summary>
    /// <param name="onLogLine">Receives every line the tool prints while it runs (optional).</param>
    public static ModelTestResult TestLlama(
        string llama,
        string model,
        ModelInfo? modelInfo,
        SystemDetector.Runner runner,
        int threads,
        string? scratchDir = null,
        Action<string>? onLogLine = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var scratch = scratchDir ?? ScratchPath();
        Directory.CreateDirectory(scratch);
        var promptFile = Path.Combine(scratch, "prompt.txt");
        File.WriteAllText(promptFile, LlamaPrompt);
        var stopwatch = Stopwatch.StartNew();
        var (returnCode, output) = runner(
            LlamaCommand(llama, model, promptFile, threads, modelInfo, cpuOnly: false), null, TimeoutMs);
        if (returnCode != 0 && LlamaRuntime.IsGpuMemoryFailure(output))
        {
            onLogLine?.Invoke("GPU memory is insufficient; retrying on the CPU ...");
            (returnCode, output) = runner(
                LlamaCommand(llama, model, promptFile, threads, modelInfo, cpuOnly: true), null, TimeoutMs);
        }

        return Result("llama", returnCode, output, stopwatch.Elapsed, onLogLine);
    }

    private static ModelTestResult Run(string tool, string[] command, SystemDetector.Runner runner, Action<string>? onLogLine)
    {
        var stopwatch = Stopwatch.StartNew();
        var (returnCode, output) = runner(command, null, TimeoutMs);
        return Result(tool, returnCode, output, stopwatch.Elapsed, onLogLine);
    }

    /// <summary>
    /// Loads the Transcribe 2 model (<paramref name="decoder"/> with its
    /// audio encoder <paramref name="encoder"/>) into llama.cpp's server
    /// (<paramref name="llamaServer"/>) and stops it again - the model is
    /// verified where the transcription runs it (<see
    /// cref="Transcribe2.StartServerAsync"/>). The silent test audio has no
    /// speech to transcribe, so loading the model is the test; a server
    /// that fails fails the test.
    /// </summary>
    /// <param name="onLogLine">Receives the server's lines while it loads (optional).</param>
    [ExcludeFromCodeCoverage] // real process and network I/O (the orchestration is tested with injected seams)
    public static async Task<ModelTestResult> TestTranscribe2(
        string llamaServer,
        string decoder,
        string encoder,
        int threads,
        Action<string>? onLogLine = null,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        using var server = await Transcribe2.StartServerAsync(
            llamaServer, decoder, encoder, Transcribe2.FreePort(), threads,
            Transcribe2.DefaultStarter, Transcribe2.DefaultHttp, Task.Delay, Transcribe2.ServerReadyTimeoutMs,
            _ => { }, onLogLine, cancellationToken).ConfigureAwait(false);
        return new ModelTestResult(true, stopwatch.Elapsed.TotalSeconds, "");
    }

    private static ModelTestResult Result(string tool, int returnCode, string output, TimeSpan elapsed, Action<string>? onLogLine)
    {
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            onLogLine?.Invoke(line);
        }

        return new ModelTestResult(returnCode == 0, elapsed.TotalSeconds,
            returnCode == 0 ? "" : $"{tool} exited with code {returnCode}: {Transcriber.Tail(output)}");
    }
}
