using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class AppPathsTests
{
    [Fact]
    public void BaseDir_IsTranscribeUnderAppData()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        Assert.Equal(Path.Combine(appData, "transcribe"), AppPaths.BaseDir);
    }

    [Fact]
    public void BuildArea_IsTranscribeUnderTemp()
    {
        Assert.Equal(Provisioner.DefaultBuildArea(), AppPaths.BuildArea);
        Assert.EndsWith(Path.Combine("transcribe"), Provisioner.DefaultBuildArea());
    }

    [Fact]
    public void DefaultRecordingsDir_IsTranscribeUnderDocuments()
    {
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        Assert.Equal(Path.Combine(documents, "transcribe"), AppPaths.DefaultRecordingsDir);
    }
}

public class PlaudStateTests
{
    [Fact]
    public void Save_Load_RoundTrips()
    {
        using var dir = new TempDir();
        PlaudState.SaveRecordingsDir(@"D:\recordings", dir.Path);
        Assert.Equal(@"D:\recordings", PlaudState.LoadRecordingsDir(dir.Path));
        Assert.True(File.Exists(Path.Combine(dir.Path, PlaudState.FileName)));
    }

    [Fact]
    public void Save_StoresAbsolutePathAndNoTempLeftover()
    {
        using var dir = new TempDir();
        var relative = Path.Combine(dir.Path, "recordings");
        Directory.CreateDirectory(relative);
        PlaudState.SaveRecordingsDir(relative, dir.Path);
        var state = PlaudState.LoadRecordingsDir(dir.Path)!;
        Assert.Equal(Path.GetFullPath(relative), state);
        Assert.Equal([Path.Combine(dir.Path, PlaudState.FileName)], Directory.GetFiles(dir.Path));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{broken")]
    [InlineData("{\"schema\": 9, \"recordings_dir\": \"C:\\x\"}")]
    [InlineData("{\"recordings_dir\": \"C:\\x\"}")]
    [InlineData("{\"schema\": 1}")]
    [InlineData("{\"schema\": 1, \"recordings_dir\": 42}")]
    public void Load_MissingCorruptOrInvalidReturnsNull(string content)
    {
        using var dir = new TempDir();
        if (content is not "")
        {
            File.WriteAllText(Path.Combine(dir.Path, PlaudState.FileName), content);
        }

        Assert.Null(PlaudState.LoadRecordingsDir(dir.Path));
    }
}
