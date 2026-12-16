using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Transcribe.Core;

/// <summary>
/// A processor power setting's value index on AC power and on battery (DC)
/// power; both are written, so the setting holds whichever power source the
/// machine is on.
/// </summary>
public sealed record PowerValue(uint Ac, uint Dc);

/// <summary>
/// The Windows power settings that decide how much power the APU may draw
/// - the knobs an app can set without a driver or administrator rights: the
/// power mode overlay (<see cref="Overlay"/>; Settings &gt; System &gt; Power
/// &amp; battery &gt; Power mode), the processor boost mode (<see
/// cref="BoostMode"/>: 0 = disabled, the CPU does not boost above its base
/// clock) and the energy performance preference (<see
/// cref="EnergyPreference"/>: 0 = performance ... 100 = efficiency). A
/// <see langword="null"/> setting is one the machine does not have: it is
/// left alone.
/// </summary>
public sealed record PowerSettings(Guid Overlay, PowerValue? BoostMode, PowerValue? EnergyPreference)
{
    /// <summary>
    /// Windows' "Best power efficiency" power mode: the overlay of the
    /// <see cref="PowerStepDown.Reduced">reduced</see> settings. (The
    /// balanced mode is the empty GUID.)
    /// </summary>
    public static readonly Guid BestPowerEfficiency = new("961cc777-2547-4f9d-8174-7d86181b8a7a");
}

/// <summary>The machine's power settings (the real one calls Windows' power API).</summary>
public interface IPowerSettings
{
    /// <summary>The settings in effect, or <see langword="null"/> when they cannot be read.</summary>
    PowerSettings? Read();

    /// <summary>
    /// Applies <paramref name="settings"/>: the power mode must be set (a
    /// failure throws); the processor settings are best effort (a machine
    /// may not have one: such a write is ignored). A <see langword="null"/>
    /// setting is left alone.
    /// </summary>
    void Write(PowerSettings settings);
}

/// <summary>
/// Lowers the APU's power budget while the chip is too hot, with the knobs
/// Windows lets an app set (no driver, no administrator rights): the power
/// mode "Best power efficiency", the processor boost disabled and the
/// energy preference at maximum efficiency - the tool keeps running, cooler
/// and slower. <see cref="ThermalThrottle"/> reduces the power at the
/// temperature limit and pauses the tool only as the safety net above it
/// (<see cref="ThermalThrottle.PauseAboveLimit"/>). The user's settings are
/// written to a recovery file (<see cref="RecoveryFile"/>) before the first
/// change, so they are restored after a crash (<see cref="Recover"/>) as
/// well as by <see cref="Restore"/>. The throttle calls it under its lock.
/// </summary>
public sealed class PowerStepDown
{
    /// <summary>
    /// The file that keeps the user's power settings from the first change
    /// until they are restored: when the app ends in between (a crash),
    /// <see cref="Recover"/> puts them back at the next start.
    /// </summary>
    public const string RecoveryFileName = "power-recovery.json";

    /// <summary>
    /// The settings of the reduced power: the "Best power efficiency" power
    /// mode, no boost, maximum energy efficiency. (A setting the machine
    /// does not have is left alone: <see cref="Reduce"/> takes it out.)
    /// </summary>
    public static readonly PowerSettings Reduced = new(PowerSettings.BestPowerEfficiency, new(0, 0), new(100, 100));

    private readonly IPowerSettings _settings;
    private readonly string _recoveryFile;
    private PowerSettings? _original;

    /// <param name="settings">The machine's power settings.</param>
    /// <param name="recoveryFile">
    /// Where the user's settings are kept while reduced (<see
    /// cref="RecoveryFile"/>); the directory must exist.
    /// </param>
    public PowerStepDown(IPowerSettings settings, string recoveryFile)
    {
        _settings = settings;
        _recoveryFile = recoveryFile;
    }

    /// <summary>
    /// The step-down for the app: Windows' power settings and the recovery
    /// file <see cref="RecoveryFile">below</see> <paramref name="baseDir"/>
    /// (the app's directory).
    /// </summary>
    public static PowerStepDown Create(string baseDir) =>
        new(new WindowsPowerSettings(), RecoveryFile(baseDir));

    /// <summary>The recovery file below <paramref name="baseDir"/>.</summary>
    public static string RecoveryFile(string baseDir) => Path.Combine(baseDir, RecoveryFileName);

    /// <summary>True while the power is reduced (the user's settings are not in effect).</summary>
    public bool IsReduced => _original is not null;

    /// <summary>
    /// Reduces the power: the user's settings are read and written to the
    /// recovery file first, then the <see cref="Reduced"/> settings (the
    /// ones the machine has) are applied. True once the power is reduced (it
    /// was already, or is now); false when the settings could not be read or
    /// written - then the user's settings are in effect.
    /// </summary>
    public bool Reduce()
    {
        if (IsReduced)
        {
            return true;
        }

        var original = _settings.Read();
        if (original is null)
        {
            return false; // nothing is known about the settings: nothing is changed
        }

        try
        {
            AtomicWrite.Write(_recoveryFile, JsonSerializer.Serialize(original));
            _settings.Write(ReducedFor(original));
            _original = original;
            return true;
        }
        catch (Exception)
        {
            // the recovery file could not be written, or the settings could
            // not be applied (maybe only some of them): the user's settings
            // are put back
            if (TryRestore(original))
            {
                Forget();
            }

            return false;
        }
    }

    /// <summary>
    /// Puts the user's settings back and removes the recovery file. False
    /// when the power was not reduced, or the settings could not be written:
    /// then the power stays reduced and the recovery file stays for a later
    /// attempt (or the next start).
    /// </summary>
    public bool Restore()
    {
        if (_original is not { } original || !TryRestore(original))
        {
            return false;
        }

        _original = null;
        Forget();
        return true;
    }

    /// <summary>
    /// Puts the settings of a recovery file back - the app ended while the
    /// power was reduced (a crash) - and removes the file. False when there
    /// is no such file, when it cannot be read (it is removed then: nothing
    /// can be restored from it), or when the settings cannot be written (the
    /// file stays for the next start).
    /// </summary>
    /// <param name="recoveryFile">The file <see cref="RecoveryFile"/> names.</param>
    /// <param name="settings">The machine's power settings (the real ones by default).</param>
    public static bool Recover(string recoveryFile, IPowerSettings? settings = null) =>
        new PowerStepDown(settings ?? new WindowsPowerSettings(), recoveryFile).RecoverSaved();

    private bool RecoverSaved()
    {
        var saved = ReadRecovery();
        if (saved is null)
        {
            Forget(); // nothing to restore from: the file goes
            return false;
        }

        if (!TryRestore(saved))
        {
            return false; // the settings could not be written: the file stays for the next start
        }

        Forget();
        return true;
    }

    private PowerSettings? ReadRecovery()
    {
        try
        {
            return JsonSerializer.Deserialize<PowerSettings>(File.ReadAllText(_recoveryFile));
        }
        catch (Exception)
        {
            return null; // no file, or an unreadable one
        }
    }

    private bool TryRestore(PowerSettings settings)
    {
        try
        {
            _settings.Write(settings);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private void Forget()
    {
        try
        {
            File.Delete(_recoveryFile);
        }
        catch (Exception)
        {
            // best effort: a leftover file restores the same settings at the next start
        }
    }

    /// <summary>The <see cref="Reduced"/> settings without the ones the machine does not have.</summary>
    private static PowerSettings ReducedFor(PowerSettings original) =>
        Reduced with
        {
            BoostMode = original.BoostMode is null ? null : Reduced.BoostMode,
            EnergyPreference = original.EnergyPreference is null ? null : Reduced.EnergyPreference,
        };
}

/// <summary>The machine's power settings through Windows' power API (powrprof.dll).</summary>
[ExcludeFromCodeCoverage] // OS seam: Windows' power API
public sealed class WindowsPowerSettings : IPowerSettings
{
    private static readonly Guid Processor = new("54533251-82be-4824-96c1-47b60b740d00"); // SUB_PROCESSOR
    private static readonly Guid BoostMode = new("be337238-0d82-4146-a960-4f3749d470c7"); // PERFBOOSTMODE
    private static readonly Guid EnergyPreference = new("36687f9e-e3a5-4dbf-b1dc-15eb381c6863"); // PERFENERGYPREFERENCE

    /// <summary>The settings in effect, or <see langword="null"/> when they cannot be read.</summary>
    public PowerSettings? Read()
    {
        if (PowerGetEffectiveOverlayScheme(out var overlay) != 0 || ActiveScheme() is not { } scheme)
        {
            return null;
        }

        return new PowerSettings(overlay, Read(scheme, BoostMode), Read(scheme, EnergyPreference));
    }

    /// <summary>Applies the settings (the power mode must be set; the processor settings are best effort).</summary>
    public void Write(PowerSettings settings)
    {
        if (PowerSetActiveOverlayScheme(settings.Overlay) != 0)
        {
            throw new InvalidOperationException("The power mode could not be set.");
        }

        // the processor settings belong to the active power scheme
        if (ActiveScheme() is not { } scheme)
        {
            return;
        }

        if (settings.BoostMode is { } boost)
        {
            Write(scheme, BoostMode, boost);
        }

        if (settings.EnergyPreference is { } preference)
        {
            Write(scheme, EnergyPreference, preference);
        }
    }

    private static PowerValue? Read(Guid scheme, Guid setting) =>
        PowerReadACValueIndex(IntPtr.Zero, scheme, Processor, setting, out var ac) == 0
            && PowerReadDCValueIndex(IntPtr.Zero, scheme, Processor, setting, out var dc) == 0
                ? new PowerValue(ac, dc)
                : null;

    private static void Write(Guid scheme, Guid setting, PowerValue value)
    {
        _ = PowerWriteACValueIndex(IntPtr.Zero, scheme, Processor, setting, value.Ac);
        _ = PowerWriteDCValueIndex(IntPtr.Zero, scheme, Processor, setting, value.Dc);
        _ = PowerSetActiveScheme(IntPtr.Zero, scheme); // applies the scheme's new values
    }

    private static Guid? ActiveScheme()
    {
        if (PowerGetActiveScheme(IntPtr.Zero, out var pointer) != 0)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStructure<Guid>(pointer);
        }
        finally
        {
            LocalFree(pointer);
        }
    }

    [DllImport("powrprof.dll")] private static extern uint PowerGetActiveScheme(IntPtr userPowerKey, out IntPtr activePolicyGuid);
    [DllImport("powrprof.dll")] private static extern uint PowerSetActiveScheme(IntPtr rootPowerKey, in Guid schemeGuid);
    [DllImport("powrprof.dll")] private static extern uint PowerGetEffectiveOverlayScheme(out Guid effectiveOverlayGuid);
    [DllImport("powrprof.dll")] private static extern uint PowerSetActiveOverlayScheme(in Guid overlaySchemeGuid);
    [DllImport("powrprof.dll")] private static extern uint PowerReadACValueIndex(IntPtr rootPowerKey, in Guid schemeGuid, in Guid subGroupGuid, in Guid settingGuid, out uint valueIndex);
    [DllImport("powrprof.dll")] private static extern uint PowerReadDCValueIndex(IntPtr rootPowerKey, in Guid schemeGuid, in Guid subGroupGuid, in Guid settingGuid, out uint valueIndex);
    [DllImport("powrprof.dll")] private static extern uint PowerWriteACValueIndex(IntPtr rootPowerKey, in Guid schemeGuid, in Guid subGroupGuid, in Guid settingGuid, uint valueIndex);
    [DllImport("powrprof.dll")] private static extern uint PowerWriteDCValueIndex(IntPtr rootPowerKey, in Guid schemeGuid, in Guid subGroupGuid, in Guid settingGuid, uint valueIndex);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr handle);
}
