using System.Text.Json;
using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class StateTests
{
    private static Dictionary<string, object?> WithNullableValues(Dictionary<string, object> state) =>
        state.ToDictionary(pair => pair.Key, pair => (object?)pair.Value);

    [Fact]
    public void Save_Load_RoundTripsBackendAndTools()
    {
        using var dir = new TempDir();
        EnvironmentState.Save(dir.Path, "cuda",
            new Dictionary<string, (string, string)>
            {
                ["whisper"] = ("tools/whisper/bin/whisper-cli.exe", "b520"),
                ["llama"] = ("tools/llama/bin/llama-cli.exe", "src-b510"),
            });

        var state = EnvironmentState.Load(dir.Path)!;
        Assert.Equal(2, (int)(long)state["schema"]!);
        Assert.Equal("cuda", (string)state["backend"]!);
        Assert.NotNull(state["created_at"]);
        Assert.NotNull(state["updated_at"]);
        var tools = (Dictionary<string, object>)state["tools"]!;
        var whisper = (Dictionary<string, object>)tools["whisper"]!;
        Assert.Equal("tools/whisper/bin/whisper-cli.exe", (string)whisper["binary"]!);
        Assert.Equal("b520", (string)whisper["version"]!);
        Assert.False(whisper.ContainsKey("backend")); // no per-tool backends given
    }

    [Fact]
    public void Save_WithToolBackendsRecordsThemPerTool()
    {
        using var dir = new TempDir();
        EnvironmentState.Save(dir.Path, "vulkan",
            new Dictionary<string, (string, string)>
            {
                ["whisper"] = ("tools/whisper/bin/whisper-cli.exe", "b520"),
                ["llama"] = ("tools/llama/bin/llama-cli.exe", "b520"),
            },
            backendsByTool: new Dictionary<string, string> { ["whisper"] = "vulkan", ["llama"] = "sycl" });

        var state = EnvironmentState.Load(dir.Path)!;
        var tools = (Dictionary<string, object>)state["tools"]!;
        Assert.Equal("vulkan", (string)((Dictionary<string, object>)tools["whisper"])["backend"]!);
        Assert.Equal("sycl", (string)((Dictionary<string, object>)tools["llama"])["backend"]!);
    }

    [Fact]
    public void Load_LegacySchema1StillLoads()
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, EnvironmentState.FileName),
            "{\"schema\": 1, \"backend\": \"vulkan\", \"tools\": {\"whisper\": {\"binary\": \"b\", \"version\": \"1\"}}}");
        var state = EnvironmentState.Load(dir.Path)!;
        Assert.Equal("vulkan", (string)state["backend"]!);
    }

    [Fact]
    public void Save_WritesAtomicallyWithoutTempFilesLeft()
    {
        using var dir = new TempDir();
        EnvironmentState.Save(dir.Path, "cpu",
            new Dictionary<string, (string, string)> { ["whisper"] = ("tools/whisper/bin/whisper-cli.exe", "1") });
        Assert.Equal(
            [Path.Combine(dir.Path, EnvironmentState.FileName)],
            Directory.GetFiles(dir.Path));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{not json")]
    [InlineData("[1,2,3]")]
    [InlineData("{\"schema\": 3, \"backend\": \"cpu\"}")]
    [InlineData("{\"backend\": \"cpu\"}")]
    public void Load_MissingCorruptOrWrongSchemaReturnsNull(string content)
    {
        using var dir = new TempDir();
        if (content is not "")
        {
            File.WriteAllText(Path.Combine(dir.Path, EnvironmentState.FileName), content);
        }

        Assert.Null(EnvironmentState.Load(dir.Path));
    }

    [Fact]
    public void Load_UnwrapsNumbersBooleansNullsAndArrays()
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, EnvironmentState.FileName),
            "{\"schema\": 1, \"flag\": true, \"off\": false, \"note\": null, \"count\": 3, \"pi\": 1.5, \"list\": [\"a\", 2]}");
        var state = EnvironmentState.Load(dir.Path)!;
        Assert.True((bool)state["flag"]!);
        Assert.False((bool)state["off"]!);
        Assert.Null(state["note"]);
        Assert.Equal(3L, (long)state["count"]!);
        Assert.Equal(1.5, (double)state["pi"]!);
        var list = (List<object?>)state["list"]!;
        Assert.Equal(new object?[] { "a", 2L }, list);
    }

    [Fact]
    public void Unwrap_UndefinedElementsMapToNull()
    {
        // A default JsonElement is Undefined; the defensive arm maps it to null
        // (live documents never yield Undefined, so this exercises the arm only).
        var unwrap = typeof(EnvironmentState)
            .GetMethod("Unwrap", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        Assert.Null(unwrap.Invoke(null, [default(JsonElement)]));
    }

    [Fact]
    public void IsCurrent_TrueWhenAllBinariesExist()
    {
        using var dir = new TempDir();
        dir.CreateFile("tools/whisper/bin/whisper-cli.exe");
        dir.CreateFile("tools/llama/bin/llama-cli.exe");
        var state = EnvironmentState.Save(dir.Path, "cpu",
            new Dictionary<string, (string, string)>
            {
                ["whisper"] = ("tools/whisper/bin/whisper-cli.exe", "1"),
                ["llama"] = ("tools/llama/bin/llama-cli.exe", "2"),
            });
        Assert.True(EnvironmentState.IsCurrent(WithNullableValues(state), dir.Path));
    }

    [Fact]
    public void IsCurrent_FalseWhenBinaryMissing()
    {
        using var dir = new TempDir();
        dir.CreateFile("tools/whisper/bin/whisper-cli.exe");
        var state = EnvironmentState.Save(dir.Path, "cpu",
            new Dictionary<string, (string, string)>
            {
                ["whisper"] = ("tools/whisper/bin/whisper-cli.exe", "1"),
                ["llama"] = ("tools/llama/bin/llama-cli.exe", "2"), // file absent
            });
        Assert.False(EnvironmentState.IsCurrent(WithNullableValues(state), dir.Path));
    }

    [Fact]
    public void IsCurrent_FalseForEmptyOrMalformedTools()
    {
        using var dir = new TempDir();
        var emptyTools = EnvironmentState.Save(dir.Path, "cpu", new Dictionary<string, (string, string)>());
        Assert.False(EnvironmentState.IsCurrent(WithNullableValues(emptyTools), dir.Path));

        var noToolsKey = new Dictionary<string, object?> { ["backend"] = "cpu" };
        Assert.False(EnvironmentState.IsCurrent(noToolsKey, dir.Path));

        var badEntry = new Dictionary<string, object?>
        {
            ["tools"] = new Dictionary<string, object> { ["whisper"] = "not-a-dict" },
        };
        Assert.False(EnvironmentState.IsCurrent(badEntry, dir.Path));

        var missingBinary = new Dictionary<string, object?>
        {
            ["tools"] = new Dictionary<string, object> { ["whisper"] = new Dictionary<string, object> { ["version"] = "1" } },
        };
        Assert.False(EnvironmentState.IsCurrent(missingBinary, dir.Path));
    }
}
