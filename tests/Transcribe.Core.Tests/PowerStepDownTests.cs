using System.Text.Json;
using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class PowerStepDownTests
{
    /// <summary>
    /// The machine's power settings as a seam: what is in effect, the writes
    /// made, and how many of the next writes fail.
    /// </summary>
    private sealed class SettingsSeam : IPowerSettings
    {
        public PowerSettings? Current { get; set; }
        public List<PowerSettings> Writes { get; } = [];
        public int FailWrites { get; set; }

        public PowerSettings? Read() => Current;

        public void Write(PowerSettings settings)
        {
            Writes.Add(settings);
            if (FailWrites > 0)
            {
                FailWrites--;
                throw new InvalidOperationException("denied");
            }
        }
    }

    private static readonly Guid UserMode = new("11111111-1111-1111-1111-111111111111");
    private static readonly PowerSettings User = new(UserMode, new(2, 2), new(0, 0));
    private static readonly PowerSettings Reduced = new(PowerSettings.BestPowerEfficiency, new(0, 0), new(100, 100));

    private static string NewRecoveryFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "transcribe-tests", "power", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return PowerStepDown.RecoveryFile(dir);
    }

    [Fact]
    public void Reduced_AreTheBestEfficiencyModeWithoutBoostAtMaximumEfficiency()
    {
        Assert.Equal(new Guid("961cc777-2547-4f9d-8174-7d86181b8a7a"), PowerSettings.BestPowerEfficiency);
        Assert.Equal(new PowerSettings(PowerSettings.BestPowerEfficiency, new PowerValue(0, 0), new PowerValue(100, 100)), PowerStepDown.Reduced);
    }

    [Fact]
    public void RecoveryFile_AndCreate_UseTheAppsDirectory()
    {
        Assert.Equal("power-recovery.json", PowerStepDown.RecoveryFileName);
        var dir = Path.Combine(Path.GetTempPath(), "transcribe-tests", "power", Guid.NewGuid().ToString("N"));
        Assert.Equal(Path.Combine(dir, "power-recovery.json"), PowerStepDown.RecoveryFile(dir));

        // the app's step-down: Windows' settings (read only when used), not reduced
        Assert.False(PowerStepDown.Create(dir).IsReduced);
    }

    [Fact]
    public void Reduce_AppliesTheReducedSettingsAndKeepsTheUsersSettingsInTheRecoveryFile()
    {
        var seam = new SettingsSeam { Current = User };
        var file = NewRecoveryFile();
        var stepDown = new PowerStepDown(seam, file);

        Assert.False(stepDown.IsReduced);
        Assert.True(stepDown.Reduce());

        Assert.True(stepDown.IsReduced);
        Assert.Equal([Reduced], seam.Writes);
        Assert.Equal(User, JsonSerializer.Deserialize<PowerSettings>(File.ReadAllText(file)));

        // already reduced: nothing is written again
        Assert.True(stepDown.Reduce());
        Assert.Single(seam.Writes);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Reduce_LeavesTheSettingsTheMachineDoesNotHaveAlone(bool noBoost, bool noPreference)
    {
        var seam = new SettingsSeam
        {
            Current = User with
            {
                BoostMode = noBoost ? null : User.BoostMode,
                EnergyPreference = noPreference ? null : User.EnergyPreference,
            },
        };
        var stepDown = new PowerStepDown(seam, NewRecoveryFile());

        Assert.True(stepDown.Reduce());

        Assert.Equal(
            [new PowerSettings(PowerSettings.BestPowerEfficiency, noBoost ? null : Reduced.BoostMode, noPreference ? null : Reduced.EnergyPreference)],
            seam.Writes);
    }

    [Fact]
    public void Reduce_WithoutReadableSettingsChangesNothing()
    {
        var seam = new SettingsSeam { Current = null };
        var file = NewRecoveryFile();
        var stepDown = new PowerStepDown(seam, file);

        Assert.False(stepDown.Reduce());

        Assert.False(stepDown.IsReduced);
        Assert.Empty(seam.Writes);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void Reduce_WhenTheRecoveryFileCannotBeWrittenChangesNothing()
    {
        var seam = new SettingsSeam { Current = User };
        var missing = Path.Combine(Path.GetTempPath(), "transcribe-tests", "power", Guid.NewGuid().ToString("N"), "power-recovery.json");
        var stepDown = new PowerStepDown(seam, missing);

        Assert.False(stepDown.Reduce());

        Assert.False(stepDown.IsReduced);
        Assert.Equal([User], seam.Writes); // the user's settings were put back unchanged
        Assert.False(Directory.Exists(Path.GetDirectoryName(missing)));
    }

    [Fact]
    public void Reduce_WhenTheSettingsCannotBeAppliedPutsTheUsersOnesBack()
    {
        var seam = new SettingsSeam { Current = User, FailWrites = 1 };
        var file = NewRecoveryFile();
        var stepDown = new PowerStepDown(seam, file);

        Assert.False(stepDown.Reduce());

        Assert.False(stepDown.IsReduced);
        Assert.Equal([Reduced, User], seam.Writes); // the failed write, then the user's settings
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void Reduce_WhenNoSettingCanBeWrittenKeepsTheRecoveryFileForTheNextStart()
    {
        var seam = new SettingsSeam { Current = User, FailWrites = 2 };
        var file = NewRecoveryFile();
        var stepDown = new PowerStepDown(seam, file);

        Assert.False(stepDown.Reduce());

        Assert.False(stepDown.IsReduced);
        Assert.Equal([Reduced, User], seam.Writes);
        Assert.True(File.Exists(file)); // the user's settings could not be put back: the file stays
    }

    [Fact]
    public void Restore_PutsTheUsersSettingsBackOnce()
    {
        var seam = new SettingsSeam { Current = User };
        var file = NewRecoveryFile();
        var stepDown = new PowerStepDown(seam, file);
        Assert.True(stepDown.Reduce());

        Assert.True(stepDown.Restore());

        Assert.False(stepDown.IsReduced);
        Assert.Equal([Reduced, User], seam.Writes);
        Assert.False(File.Exists(file));

        // not reduced any more: nothing is written
        Assert.False(stepDown.Restore());
        Assert.Equal(2, seam.Writes.Count);
    }

    [Fact]
    public void Restore_WhenTheSettingsCannotBeWrittenStaysReducedUntilItWorks()
    {
        var seam = new SettingsSeam { Current = User };
        var file = NewRecoveryFile();
        var stepDown = new PowerStepDown(seam, file);
        Assert.True(stepDown.Reduce());
        seam.FailWrites = 1;

        Assert.False(stepDown.Restore());

        Assert.True(stepDown.IsReduced); // stays reduced ...
        Assert.True(File.Exists(file)); // ... and the file stays for the retry
        Assert.Equal([Reduced, User], seam.Writes);

        Assert.True(stepDown.Restore());

        Assert.False(stepDown.IsReduced);
        Assert.False(File.Exists(file));
        Assert.Equal([Reduced, User, User], seam.Writes);
    }

    [Fact]
    public void Recover_WithoutARecoveryFileChangesNothing()
    {
        var seam = new SettingsSeam { Current = User };
        var file = NewRecoveryFile();

        Assert.False(PowerStepDown.Recover(file, seam));

        Assert.Empty(seam.Writes);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void Recover_PutsTheSettingsOfALeftoverFileBack()
    {
        var seam = new SettingsSeam { Current = Reduced }; // the app crashed while reduced
        var file = NewRecoveryFile();
        File.WriteAllText(file, JsonSerializer.Serialize(User));

        Assert.True(PowerStepDown.Recover(file, seam));

        Assert.Equal([User], seam.Writes);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void Recover_RemovesAnUnreadableFile()
    {
        var seam = new SettingsSeam { Current = User };
        var file = NewRecoveryFile();
        File.WriteAllText(file, "not json");

        Assert.False(PowerStepDown.Recover(file, seam));

        Assert.Empty(seam.Writes); // nothing could be restored from it
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void Recover_WhenTheSettingsCannotBeWrittenKeepsTheFileForTheNextStart()
    {
        var seam = new SettingsSeam { Current = Reduced, FailWrites = 1 };
        var file = NewRecoveryFile();
        File.WriteAllText(file, JsonSerializer.Serialize(User));

        Assert.False(PowerStepDown.Recover(file, seam));

        Assert.Equal([User], seam.Writes);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public void Recover_WithoutAFileUsesTheWindowsSettings()
    {
        // without a recovery file nothing is read from or written to Windows
        Assert.False(PowerStepDown.Recover(Path.Combine(Path.GetTempPath(), "transcribe-tests", Guid.NewGuid().ToString("N") + ".json")));
    }
}
