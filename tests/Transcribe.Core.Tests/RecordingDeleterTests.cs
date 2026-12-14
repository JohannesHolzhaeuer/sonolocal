using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class RecordingDeleterTests
{
    private static (string RecordingsDir, string StateDir, TempDir Temp) CreateLibrary(string id)
    {
        var tmp = new TempDir();
        var recordingsDir = System.IO.Path.Combine(tmp.Path, "recordings");
        Directory.CreateDirectory(System.IO.Path.Combine(recordingsDir, id));
        return (recordingsDir, System.IO.Path.Combine(tmp.Path, "state"), tmp);
    }

    private static void SaveSettings(string stateDir, string id)
    {
        AppState.Save(new AppSettings(@"D:\recordings", "cpu", null, null, null)
        {
            Profiles = [new Profile("A")],
        }, stateDir);
        AppState.SaveFileSettings(id, new FileSettings(Profile: "A"), stateDir);
    }

    [Fact]
    public async Task DeleteAsync_MovesTheRecordingDirectoryToTheTrash()
    {
        var (recordingsDir, stateDir, tmp) = CreateLibrary("1700000000");
        try
        {
            SaveSettings(stateDir, "1700000000");
            string? trashed = null;
            var deleter = new RecordingDeleter(async path =>
            {
                trashed = path;
                return null;
            });

            var error = await deleter.DeleteAsync(recordingsDir, "1700000000", stateDir);

            Assert.Null(error);
            Assert.Equal(System.IO.Path.Combine(recordingsDir, "1700000000"), trashed);
            Assert.Null(AppState.LoadFileSettings("1700000000", stateDir));
        }
        finally
        {
            tmp.Dispose();
        }
    }

    [Fact]
    public async Task DeleteAsync_KeepsTheSettingsWhenTheTrashFails()
    {
        var (recordingsDir, stateDir, tmp) = CreateLibrary("1700000001");
        try
        {
            SaveSettings(stateDir, "1700000001");
            var failure = new UnauthorizedAccessException("no access");
            var deleter = new RecordingDeleter(_ => Task.FromResult<Exception?>(failure));

            var error = await deleter.DeleteAsync(recordingsDir, "1700000001", stateDir);

            Assert.Same(failure, error);
            Assert.NotNull(AppState.LoadFileSettings("1700000001", stateDir)); // retryable
        }
        finally
        {
            tmp.Dispose();
        }
    }

    [Fact]
    public async Task DeleteAsync_IsIdempotentWhenTheDirectoryIsGone()
    {
        var (recordingsDir, stateDir, tmp) = CreateLibrary("1700000002");
        try
        {
            Directory.Delete(System.IO.Path.Combine(recordingsDir, "1700000002"));
            SaveSettings(stateDir, "1700000002");
            var called = false;
            var deleter = new RecordingDeleter(_ =>
            {
                called = true;
                return Task.FromResult<Exception?>(null);
            });

            var error = await deleter.DeleteAsync(recordingsDir, "1700000002", stateDir);

            Assert.Null(error);
            Assert.False(called);
            Assert.Null(AppState.LoadFileSettings("1700000002", stateDir));
        }
        finally
        {
            tmp.Dispose();
        }
    }

    [Fact]
    public async Task DeleteAsync_ToleratesAMissingStateFile()
    {
        var (recordingsDir, stateDir, tmp) = CreateLibrary("1700000003");
        try
        {
            var deleter = new RecordingDeleter(_ => Task.FromResult<Exception?>(null));

            var error = await deleter.DeleteAsync(recordingsDir, "1700000003", stateDir);

            Assert.Null(error);
            Assert.Null(AppState.Load(stateDir));
        }
        finally
        {
            tmp.Dispose();
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData(@"a\b")]
    [InlineData(@"C:\evil")]
    public async Task DeleteAsync_RejectsIdsThatEscapeTheRecordingsDirectory(string id)
    {
        var (_, stateDir, tmp) = CreateLibrary("1700000004");
        try
        {
            var deleter = new RecordingDeleter(_ => Task.FromResult<Exception?>(null));

            await Assert.ThrowsAsync<ArgumentException>(() => deleter.DeleteAsync(@"D:\recordings", id, stateDir));
        }
        finally
        {
            tmp.Dispose();
        }
    }

    [Fact]
    public void TheConstructor_RequiresATrashDeleter()
    {
        Assert.Throws<ArgumentNullException>(() => new RecordingDeleter(null!));
    }
}
