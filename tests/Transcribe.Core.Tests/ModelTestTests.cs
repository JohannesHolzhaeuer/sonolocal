using System.Text;
using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class ModelTestTests
{
    [Fact]
    public void Describe_NamesTheOutcomeAndTheTime()
    {
        Assert.Equal("ok in 3.4 s", new ModelTestResult(true, 3.42, "").Describe());
        Assert.Equal(
            "failed after 12.0 s: whisper exited with code 1",
            new ModelTestResult(false, 11.99, "whisper exited with code 1").Describe());
    }

    [Fact]
    public void WriteSilenceWav_WritesA16KhzMonoPcmFile()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "silence.wav");

        ModelTest.WriteSilenceWav(path, 2);

        var bytes = File.ReadAllBytes(path);
        Assert.Equal(44 + (2 * 16_000 * 2), bytes.Length);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(bytes, 0, 4));
        Assert.Equal(36 + (2 * 16_000 * 2), BitConverter.ToInt32(bytes, 4));
        Assert.Equal("WAVE", Encoding.ASCII.GetString(bytes, 8, 4));
        Assert.Equal("fmt ", Encoding.ASCII.GetString(bytes, 12, 4));
        Assert.Equal(16, BitConverter.ToInt32(bytes, 16));
        Assert.Equal(1, BitConverter.ToUInt16(bytes, 20)); // PCM
        Assert.Equal(1, BitConverter.ToUInt16(bytes, 22)); // mono
        Assert.Equal(16_000, BitConverter.ToInt32(bytes, 24));
        Assert.Equal(32_000, BitConverter.ToInt32(bytes, 28));
        Assert.Equal(2, BitConverter.ToUInt16(bytes, 32));
        Assert.Equal(16, BitConverter.ToUInt16(bytes, 34));
        Assert.Equal("data", Encoding.ASCII.GetString(bytes, 36, 4));
        Assert.Equal(2 * 16_000 * 2, BitConverter.ToInt32(bytes, 40));
        Assert.All(bytes[44..], b => Assert.Equal(0, b));
    }

    [Fact]
    public void ScratchPath_LiesInTheBuildArea()
    {
        using var dir = new TempDir();

        Assert.Equal(
            Path.Combine(Provisioner.DefaultBuildArea(), "model-test"), ModelTest.ScratchPath());
        Assert.Equal(
            Path.Combine(dir.Path, "scratch", "model-test"), ModelTest.ScratchPath(Path.Combine(dir.Path, "scratch")));
    }

    [Fact]
    public void LlamaCommand_GeneratesAFewTokensOnTheGpuOrTheCpu()
    {
        var qwen4 = Models.Resolve("llama", "Qwen3-8B-Q4_K_M.gguf") with { RuntimeProfile = "qwen4" };

        var gpu = ModelTest.LlamaCommand("llama-cli", "model.gguf", "prompt.txt", 8, qwen4, cpuOnly: false);
        var cpu = ModelTest.LlamaCommand("llama-cli", "model.gguf", "prompt.txt", 8, null, cpuOnly: true);

        Assert.Equal(
            ["llama-cli", "-m", "model.gguf", "-f", "prompt.txt", "-st", "--no-display-prompt", "--no-warmup",
             "-c", "512", "-n", "16",
             "--load-mode", "mmap", "--lazy-mode", "on", "-ot", "per_layer_token_embd=CPU", "--reasoning", "off",
             "-t", "8"],
            gpu);
        Assert.Equal(
            ["llama-cli", "-m", "model.gguf", "-f", "prompt.txt", "-st", "--no-display-prompt", "--no-warmup",
             "-c", "512", "-n", "16", "-ngl", "0", "-t", "8"],
            cpu);
    }

    [Fact]
    public void TestWhisper_RunsTheModelOnTheSilentAudio()
    {
        using var dir = new TempDir();
        var commands = new List<string[]>();
        var lines = new List<string>();

        var result = ModelTest.TestWhisper(
            "whisper-cli", "ggml-base.bin",
            (command, environment, timeout) =>
            {
                commands.Add(command);
                Assert.Null(environment);
                Assert.Equal(ModelTest.TimeoutMs, timeout);
                return (0, "whisper_init_state: loading model\n");
            },
            threads: 4,
            scratchDir: dir.Path,
            onLogLine: lines.Add,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Ok);
        Assert.True(result.Seconds >= 0);
        Assert.Equal("", result.Detail);
        var command = Assert.Single(commands);
        Assert.Equal("whisper-cli", command[0]);
        Assert.Contains("ggml-base.bin", command);
        Assert.Contains(Path.Combine(dir.Path, "silence.wav"), command);
        Assert.True(File.Exists(Path.Combine(dir.Path, "silence.wav")));
        Assert.Equal(["whisper_init_state: loading model"], lines);
    }

    [Fact]
    public void TestWhisper_ReportsAFailedRun()
    {
        var result = ModelTest.TestWhisper(
            "whisper-cli", "ggml-base.bin",
            (_, _, _) => (1, "error: failed to load model"),
            threads: 2,
            scratchDir: Path.Combine(new TempDir().Path, "scratch"),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Ok);
        Assert.Equal("whisper exited with code 1: error: failed to load model", result.Detail);
    }

    [Fact]
    public void TestLlama_GeneratesAFewTokensFromThePromptFile()
    {
        using var dir = new TempDir();
        var commands = new List<string[]>();

        var result = ModelTest.TestLlama(
            "llama-cli", "model.gguf", null,
            (command, _, _) =>
            {
                commands.Add(command);
                return (0, "Hello there!");
            },
            threads: 2,
            scratchDir: dir.Path,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Ok);
        Assert.Equal("ok in 0.0 s", result.Describe());
        var command = Assert.Single(commands);
        Assert.Contains("-n", command);
        Assert.Contains("16", command);
        Assert.Equal(ModelTest.LlamaPrompt, File.ReadAllText(Path.Combine(dir.Path, "prompt.txt")));
    }

    [Fact]
    public void TestLlama_RepeatsOnTheCpuWhenTheGpuRanOutOfMemory()
    {
        using var dir = new TempDir();
        var commands = new List<string[]>();
        var lines = new List<string>();

        var result = ModelTest.TestLlama(
            "llama-cli", "model.gguf", null,
            (command, _, _) =>
            {
                commands.Add(command);
                return commands.Count == 1
                    ? (1, "vulkan: failed to allocate memory")
                    : (0, "Hello!");
            },
            threads: 2,
            scratchDir: dir.Path,
            onLogLine: lines.Add,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Ok);
        Assert.Equal(2, commands.Count);
        Assert.DoesNotContain("-ngl", commands[0]);
        Assert.Contains("-ngl", commands[1]);
        Assert.Contains("GPU memory is insufficient; retrying on the CPU ...", lines);
        Assert.Contains("Hello!", lines);
    }

    [Fact]
    public void TestLlama_ReportsAFailedRunWithoutARetry()
    {
        var commands = new List<string[]>();

        var result = ModelTest.TestLlama(
            "llama-cli", "model.gguf", null,
            (command, _, _) =>
            {
                commands.Add(command);
                return (2, "llama_model_load: error loading model");
            },
            threads: 2,
            scratchDir: Path.Combine(new TempDir().Path, "scratch"),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Ok);
        Assert.Equal("llama exited with code 2: llama_model_load: error loading model", result.Detail);
        Assert.Single(commands);
    }

    [Fact]
    public void Tests_UseTheDefaultScratchDirWhenNoneIsGiven()
    {
        var scratch = ModelTest.ScratchPath();
        try
        {
            var whisper = ModelTest.TestWhisper(
                "whisper-cli", "ggml-base.bin", (_, _, _) => (0, ""), threads: 2,
                cancellationToken: TestContext.Current.CancellationToken);
            var llama = ModelTest.TestLlama(
                "llama-cli", "model.gguf", null, (_, _, _) => (0, ""), threads: 2,
                cancellationToken: TestContext.Current.CancellationToken);

            Assert.True(whisper.Ok);
            Assert.True(llama.Ok);
            Assert.True(File.Exists(Path.Combine(scratch, "silence.wav")));
            Assert.Equal(ModelTest.LlamaPrompt, File.ReadAllText(Path.Combine(scratch, "prompt.txt")));
        }
        finally
        {
            // the default scratch is the build area's; only this test's folder goes
            if (Directory.Exists(scratch))
            {
                Directory.Delete(scratch, recursive: true);
            }
        }
    }

    [Fact]
    public void Tests_RefuseToStartWhenCancelled()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.Throws<OperationCanceledException>(
            () => ModelTest.TestWhisper("w", "m", (_, _, _) => (0, ""), 1, cancellationToken: cancellation.Token));
        Assert.Throws<OperationCanceledException>(
            () => ModelTest.TestLlama("l", "m", null, (_, _, _) => (0, ""), 1, cancellationToken: cancellation.Token));
    }
}
