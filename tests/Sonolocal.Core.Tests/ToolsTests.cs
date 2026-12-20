using Sonolocal.Core;

namespace Sonolocal.Core.Tests;

public class ToolsTests
{
    [Fact]
    public void Specs_MatchTheTwoUpstreamProjects()
    {
        Assert.Equal("whisper", Tools.Whisper.Name);
        Assert.Equal("ggerganov/whisper.cpp", Tools.Whisper.Repo);
        Assert.Contains("whisper-cli", Tools.Whisper.BinaryNames);
        Assert.Equal("https://api.github.com/repos/ggerganov/whisper.cpp/releases/latest", Tools.Whisper.LatestReleaseApiUrl);
        Assert.Equal("https://api.github.com/repos/ggerganov/llama.cpp/releases/latest", Tools.Llama.LatestReleaseApiUrl);
        Assert.Equal("llama", Tools.Llama.Name);
        Assert.Equal("ggerganov/llama.cpp", Tools.Llama.Repo);
        Assert.Contains("llama-cli", Tools.Llama.BinaryNames);
        Assert.Equal(2, Tools.All.Count);
    }

    [Theory]
    [InlineData("whisper")]
    [InlineData("llama")]
    public void ByName_Resolves(string name)
    {
        Assert.Equal(name, Tools.ByName(name).Name);
    }

    [Fact]
    public void ByName_UnknownThrows()
    {
        Assert.Throws<KeyNotFoundException>(() => Tools.ByName("gpt"));
    }

    [Theory]
    [InlineData("x86_64", "x64")]
    [InlineData("aarch64", "arm64")]
    [InlineData("riscv64", null)]
    public void ArchTag_Maps(string arch, string? expected)
    {
        Assert.Equal(expected, Tools.ArchTag(arch));
    }

    [Fact]
    public void AssetCandidates_UnsupportedOsOrArchIsEmpty()
    {
        Assert.Empty(Tools.AssetCandidates("cpu", "freebsd", "x86_64"));
        Assert.Empty(Tools.AssetCandidates("cuda", "windows", "riscv64"));
    }

    [Fact]
    public void AssetCandidates_CudaPrefersOsTaggedOverUbuntu()
    {
        var candidates = Tools.AssetCandidates("cuda", "windows", "x86_64");
        Assert.Equal("win-cuda-", candidates[0].Marker);
        Assert.Equal("ubuntu-cuda-", candidates[1].Marker);
    }

    [Fact]
    public void AssetCandidates_SyclMatchesOsTaggedBuilds()
    {
        Assert.Equal("win-sycl-", Tools.AssetCandidates("sycl", "windows", "x86_64")[0].Marker);
        Assert.Equal("linux-sycl-", Tools.AssetCandidates("sycl", "linux", "x86_64")[0].Marker);
    }

    [Fact]
    public void AssetCandidates_CpuHasExplicitCpuThenPlainAssets()
    {
        var candidates = Tools.AssetCandidates("cpu", "linux", "x86_64");
        Assert.Equal("linux-cpu-avx2-", candidates[0].Marker);
        Assert.Equal("linux-cpu-", candidates[1].Marker);
        Assert.Equal("bin-linux-x64", candidates[2].Marker);
        Assert.Equal("ubuntu-x64", candidates[3].Marker);
    }

    [Fact]
    public void AssetCandidates_CpuWindowsHasLegacyPlainBuild()
    {
        var candidates = Tools.AssetCandidates("cpu", "windows", "x86_64");
        var legacy = candidates[^1];
        Assert.Equal("bin-x64", legacy.Marker);
        Assert.Contains("ubuntu", legacy.Excluded);
        Assert.Contains("macos", legacy.Excluded);
    }

    [Fact]
    public void AssetCandidates_CpuDarwinHasMacosPlainBuild()
    {
        var candidates = Tools.AssetCandidates("cpu", "darwin", "aarch64");
        Assert.Equal("macos-arm64", candidates[^1].Marker);
    }

    [Theory]
    [InlineData("cuda", "windows", "x86_64", "whisper-bin-win-cuda-x64.zip")]
    [InlineData("cuda", "linux", "x86_64", "whisper-ubuntu-cuda-x64.tar.gz")]
    [InlineData("vulkan", "windows", "x86_64", "llama-b520-bin-win-vulkan-x64.zip")]
    [InlineData("vulkan", "linux", "x86_64", "llama-b520-bin-linux-vulkan-x64.tar.gz")]
    [InlineData("cpu", "windows", "x86_64", "whisper-bin-win-cpu-avx2-x64.zip")]
    [InlineData("cpu", "linux", "x86_64", "llama-b520-bin-linux-cpu-x64.tar.gz")]
    [InlineData("cpu", "linux", "x86_64", "llama-ubuntu-x64.tar.gz")]
    [InlineData("cpu", "windows", "x86_64", "whisper-bin-x64.zip")]
    [InlineData("cpu", "darwin", "aarch64", "whisper-bin-macos-arm64.zip")]
    [InlineData("sycl", "windows", "x86_64", "llama-b12823-bin-win-sycl-x64.zip")]
    [InlineData("sycl", "linux", "x86_64", "llama-b12823-bin-linux-sycl-x64.tar.gz")]
    public void SelectAsset_FindsMatchingAsset(string backend, string os, string arch, string asset)
    {
        Assert.Equal(asset, Tools.SelectAsset([asset], backend, os, arch));
    }

    [Fact]
    public void SelectAsset_PrefersExplicitCpuOverPlain()
    {
        var assets = new[] { "whisper-bin-win-x64.zip", "whisper-bin-win-cpu-avx2-x64.zip" };
        Assert.Equal("whisper-bin-win-cpu-avx2-x64.zip", Tools.SelectAsset(assets, "cpu", "windows", "x86_64"));
    }

    [Fact]
    public void SelectAsset_SkipsCudartVariantsForCuda()
    {
        var assets = new[] { "whisper-bin-win-cuda-cudart-x64.zip" };
        Assert.Null(Tools.SelectAsset(assets, "cuda", "windows", "x86_64"));
    }

    [Theory]
    [InlineData("whisper-bin-win-cuda-x64.zip")] // GPU asset on a cpu backend
    [InlineData("whisper-bin-linux-x64.zip")] // foreign OS
    [InlineData("whisper-bin-win-cpu-arm64.zip")] // foreign arch
    [InlineData("whisper-bin-win-cpu-x64.rar")] // unsupported archive extension
    [InlineData("whisper-android-x64.zip")]
    public void SelectAsset_RejectsNonMatchingAssets(string asset)
    {
        Assert.Null(Tools.SelectAsset([asset], "cpu", "windows", "x86_64"));
    }

    [Fact]
    public void SelectAsset_SyclBackendNeverTakesNonSyclAssets()
    {
        var assets = new[]
        {
            "llama-b12823-bin-win-cpu-x64.zip",
            "llama-b12823-bin-win-vulkan-x64.zip",
            "llama-b12823-bin-win-sycl-arm64.zip", // foreign arch
        };
        Assert.Null(Tools.SelectAsset(assets, "sycl", "windows", "x86_64"));
    }

    [Fact]
    public void SelectAsset_CpuBackendNeverTakesSyclAssets()
    {
        Assert.Null(Tools.SelectAsset(["llama-b12823-bin-win-sycl-x64.zip"], "cpu", "windows", "x86_64"));
    }

    [Fact]
    public void SelectAsset_WhisperHasNoSyclAsset()
    {
        // whisper.cpp ships no SYCL build: even a perfectly named asset does
        // not exist, so the candidate list matches nothing of its assets
        var whisperAssets = new[]
        {
            "whisper-bin-win-cpu-x64.zip",
            "whisper-bin-win-cuda-12.4.0-x64.zip",
        };
        Assert.Null(Tools.SelectAsset(whisperAssets, "sycl", "windows", "x86_64"));
    }

    [Fact]
    public void SelectAsset_UnsupportedArchIsNeverTrusted()
    {
        Assert.Null(Tools.SelectAsset(["whisper-bin-win-cuda-x64.zip"], "cuda", "windows", "riscv64"));
    }

    [Fact]
    public void SelectAsset_EmptyAssetList()
    {
        Assert.Null(Tools.SelectAsset([], "cpu", "windows", "x86_64"));
    }
}
