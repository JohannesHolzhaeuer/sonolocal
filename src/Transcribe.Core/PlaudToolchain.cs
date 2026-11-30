using System.Globalization;
using System.Text.Json;

namespace Transcribe.Core;

/// <summary>
/// Self-provisions the <c>plaude</c> CLI (Plaud Note device access) into
/// <c>&lt;base&gt;/tools/plaud/</c>: it downloads the Rust toolchain
/// (<c>rustup-init</c> with RUSTUP_HOME/CARGO_HOME inside the build area),
/// fetches the plaude-cli source tarball, applies the Windows patches
    /// (a BlueZ stub and a Linux-only gate for the <c>bluer</c> dependency), and
/// builds <c>plaude.exe</c> with cargo. The heavy parts (toolchain, source,
/// build tree) live in the build (temp) area and are marker-cached, so the
/// flow is idempotent; only the small installed binary is in the base
/// directory. The build runs with <c>--no-default-features</c>, which drops
/// plaude's transcription/LLM/diarization features (transcribe does those
/// itself with whisper.cpp and llama.cpp) and keeps the binary to a few MB.
/// All I/O dependencies (downloads, external commands) are injectable so the
/// whole flow is unit-testable offline.
/// </summary>
public sealed class PlaudToolchain
{
    /// <summary>Timeout for the rustup install (it downloads the stable toolchain, ~300 MB).</summary>
    public const int RustTimeoutMs = 20 * 60 * 1000;

    /// <summary>Timeout for the cargo build (a clean build of ~250 crates takes a few minutes).</summary>
    public const int BuildTimeoutMs = 30 * 60 * 1000;

    /// <summary>Source branch; plaude-cli publishes no releases, master is the only head.</summary>
    public const string Branch = "master";

    private const string RustupInitUrl =
        "https://static.rust-lang.org/rustup/dist/x86_64-pc-windows-msvc/rustup-init.exe";

    private static readonly Uri SourceUri =
        new($"https://codeload.github.com/Sumatoshi-tech/plaude-cli/tar.gz/refs/heads/{Branch}");

    // Windows patches: the real `btleplug` BLE-central backend (which the app
    // needs) builds cross-platform, but the BLE transport crate also carries
    // two BlueZ (Linux D-Bus) pieces that do not:
    //   (1) the GATT-peripheral implementation of the `auth bootstrap` flow -
    //       replaced with a stub that fails with an actionable error;
    //   (2) the `bluer` crate dependency itself - moved behind a Linux-only
    //       target gate, because the crate (via libdbus) does not compile on
    //       other platforms even when no code references it.
    // Everything the app needs (files, device, auth set-token, ble/usb
    // transports) is unaffected. The marker checks make a future upstream
    // change fail loudly instead of silently applying the patches to
    // different code.
    private const string BluerFile = "crates/plaud-transport-ble/src/bootstrap/bluer_peripheral.rs";
    private const string BluerMarker = "use bluer::";
    private const string StubMarker = "Transcribe stub";

    private const string BleManifest = "crates/plaud-transport-ble/Cargo.toml";
    private const string BleManifestDependencyLine = "bluer = { workspace = true, optional = true }";
    private const string BleManifestPatchedMarker = "[target.'cfg(target_os = \"linux\")'.dependencies]";

    private const string BluerStub = """
        //! Transcribe stub for the BlueZ GATT peripheral used by the `auth bootstrap` flow.
        //!
        //! The original implementation requires BlueZ (Linux D-Bus) and does not
        //! build on other platforms. This stub keeps the CLI compilable; on
        //! non-Linux hosts `plaude auth bootstrap --backend ble` fails with an
        //! actionable error pointing at `plaude auth set-token`.

        use std::time::Duration;

        use super::session::{BootstrapError, BootstrapOutcome};

        /// Bootstrap is a BlueZ (Linux) GATT-peripheral flow.
        ///
        /// # Errors
        ///
        /// Always fails on this platform with a [`BootstrapError::DecodeFailed`]
        /// explaining the available alternative.
        pub async fn run_bluer_bootstrap(_timeout_budget: Duration) -> Result<BootstrapOutcome, BootstrapError> {
            Err(BootstrapError::DecodeFailed {
                reason: "auth bootstrap requires Linux (BlueZ); on other OSes use `plaude auth set-token <32-hex-token>`"
                    .to_owned(),
            })
        }
        """;

    private readonly Provisioner.DownloadFile _downloadFile;
    private readonly SystemDetector.Runner _runner;
    private readonly Action<string> _milestone;

    /// <summary>Base directory for the installed binary (e.g. <c>%APPDATA%\transcribe</c>).</summary>
    public string BaseDir { get; }

    /// <summary>Scratch area for the toolchain, source and build (default: <c>%TEMP%\transcribe</c>).</summary>
    public string BuildArea { get; }

    /// <summary>Directory the plaude binary installs into (<c>&lt;base&gt;/tools/plaud</c>).</summary>
    public string ToolDir => Path.Combine(BaseDir, "tools", Tools.Plaud.Name);

    public PlaudToolchain(
        string baseDir,
        string? buildArea = null,
        Provisioner.DownloadFile? downloadFile = null,
        SystemDetector.Runner? runner = null,
        Action<string>? milestone = null)
    {
        BaseDir = baseDir;
        BuildArea = Path.Combine(buildArea ?? Provisioner.DefaultBuildArea(), "plaud");
        _downloadFile = downloadFile ?? Provisioner.DefaultDownloadFile;
        _runner = runner ?? SystemDetector.DefaultRunner;
        _milestone = milestone ?? (_ => { });
    }

    /// <summary>Path of the self-provisioned plaude binary, or <see langword="null"/> when not installed.</summary>
    public static string? FindInstalled(string baseDir)
    {
        var binary = Path.Combine(baseDir, "tools", Tools.Plaud.Name, "plaude.exe");
        return File.Exists(binary) ? binary : null;
    }

    /// <summary>Checks whether plaude is already installed in the base directory.</summary>
    public ToolStatus Check()
    {
        var manifestPath = Path.Combine(ToolDir, "manifest.json");
        if (!File.Exists(manifestPath))
        {
            return new ToolStatus(Tools.Plaud, false, Detail: "not installed");
        }

        string? version;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
            version = document.RootElement.TryGetProperty("version", out var v) ? v.GetString() : "?";
        }
        catch (Exception)
        {
            return new ToolStatus(Tools.Plaud, false, Detail: "manifest unreadable");
        }

        var binary = FindInstalled(BaseDir);
        if (binary is null)
        {
            return new ToolStatus(Tools.Plaud, false, Detail: "binary missing");
        }

        var relative = Path.GetRelativePath(BaseDir, binary).Replace('\\', '/');
        return new ToolStatus(Tools.Plaud, true, Path: relative, Version: version);
    }

    /// <summary>
    /// Makes sure plaude is installed: rustup + cargo (when missing), the
    /// patched source (when missing), a cargo build (when missing), and the
    /// installed binary. Never fails the flow: errors are reported through
    /// the milestone stream and a non-OK <see cref="ToolStatus"/>.
    /// </summary>
    public async Task<ToolStatus> EnsureAsync()
    {
        var status = Check();
        if (status.Ok)
        {
            return status;
        }

        try
        {
            // The build (toolchain download, cargo) is long-running; keep it off the caller's thread.
            await Task.Run(async () =>
            {
                var cargo = await EnsureRustAsync().ConfigureAwait(false);
                var source = await EnsureSourceAsync().ConfigureAwait(false);
                var binary = BuildBinary(source, cargo);
                Install(binary);
            }).ConfigureAwait(false);
        }
        catch (Exception exc)
        {
            _milestone($"ERROR plaud: {exc.Message}");
            return new ToolStatus(Tools.Plaud, false, Detail: exc.Message);
        }

        return Check();
    }

    /// <summary>Environment for rust/cargo: homes inside the build area, cargo/bin first on PATH.</summary>
    public static IDictionary<string, string> RustEnvironment(string rustDir)
    {
        var cargoBin = Path.Combine(rustDir, "cargo", "bin");
        var existing = Environment.GetEnvironmentVariable("PATH") ?? "";
        return new Dictionary<string, string>
        {
            ["RUSTUP_HOME"] = Path.Combine(rustDir, "rustup"),
            ["CARGO_HOME"] = Path.Combine(rustDir, "cargo"),
            ["PATH"] = existing.Length == 0
                ? cargoBin
                : string.Join(Path.PathSeparator, [cargoBin, existing]),
        };
    }

    // -- components -----------------------------------------------------------------

    private async Task<string> EnsureRustAsync()
    {
        var rustDir = Path.Combine(BuildArea, "rust");
        var cargo = Path.Combine(rustDir, "cargo", "bin", "cargo.exe");
        if (File.Exists(cargo))
        {
            return cargo;
        }

        var init = Path.Combine(BuildArea, "downloads", "rustup-init.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(init)!);
        Provisioner.TryDelete(init); // a leftover of an interrupted download
        _milestone("downloading rustup-init.exe ...");
        try
        {
            await _downloadFile(new Uri(RustupInitUrl), init, null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exc)
        {
            throw new ProvisionException($"could not download rustup-init.exe: {exc.Message}");
        }

        _milestone("installing the Rust toolchain (downloads the stable compiler, a few minutes) ...");
        var (rc, output) = _runner(
            [init, "-y", "--default-toolchain", "stable", "--profile", "minimal"],
            RustEnvironment(rustDir),
            RustTimeoutMs);
        if (rc != 0 || !File.Exists(cargo))
        {
            throw new ProvisionException($"rustup install failed: {Tail(output)}");
        }

        Provisioner.TryDelete(init);
        return cargo;
    }

    private async Task<string> EnsureSourceAsync()
    {
        var sourceDir = Path.Combine(BuildArea, Tools.Plaud.BuildDir);
        if (Directory.Exists(sourceDir) && IsPatched(Path.Combine(sourceDir, BluerFile))
            && IsBluerGated(Path.Combine(sourceDir, BleManifest)))
        {
            return sourceDir;
        }

        _milestone($"downloading plaude source ({Branch}) ...");
        var archive = Path.Combine(BuildArea, "downloads", "plaude-cli.tar.gz");
        Directory.CreateDirectory(Path.GetDirectoryName(archive)!);
        Provisioner.TryDelete(archive); // a leftover of an interrupted download
        try
        {
            await _downloadFile(SourceUri, archive, null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exc)
        {
            throw new ProvisionException($"could not download the plaude source: {exc.Message}");
        }

        Provisioner.DeleteDirectoryTree(sourceDir); // a partial checkout from a failed attempt
        var extractDir = Path.Combine(BuildArea, "src-extract");
        Provisioner.DeleteDirectoryTree(extractDir);
        Directory.CreateDirectory(extractDir);
        Provisioner.ExtractArchive(archive, extractDir);
        var top = Directory.EnumerateDirectories(extractDir).SingleOrDefault();
        if (top is null)
        {
            throw new ProvisionException("unexpected tarball layout for the plaude source");
        }

        Directory.Move(top, sourceDir);
        Provisioner.TryDelete(archive);
        Provisioner.DeleteDirectoryTree(extractDir);
        ApplyWindowsPatches(sourceDir);
        return sourceDir;
    }

    /// <summary>
    /// Applies the two patches that make the plaude source build on Windows:
    /// replaces the BlueZ GATT-peripheral file with the stub, and moves the
    /// <c>bluer</c> dependency in the BLE transport manifest behind a Linux-only
    /// target gate. Fails when an upstream file no longer matches the expected
    /// shape (a patch would then hide a real incompatibility). Idempotent.
    /// </summary>
    public static void ApplyWindowsPatches(string sourceDir)
    {
        var bluerFile = Path.Combine(sourceDir, BluerFile);
        if (!File.Exists(bluerFile))
        {
            throw new ProvisionException(
                "the plaude source layout changed (crates/plaud-transport-ble/src/bootstrap/bluer_peripheral.rs is missing); the Windows patch does not apply");
        }

        if (!IsPatched(bluerFile))
        {
            var original = File.ReadAllText(bluerFile);
            if (original.Contains(BluerMarker, StringComparison.Ordinal) is false)
            {
                throw new ProvisionException(
                    "the plaude source changed; the Windows bluer stub no longer applies, so the build would be wrong");
            }

            File.WriteAllText(bluerFile, BluerStub);
        }

        var manifest = Path.Combine(sourceDir, BleManifest);
        if (!File.Exists(manifest))
        {
            throw new ProvisionException(
                "the plaude source layout changed (crates/plaud-transport-ble/Cargo.toml is missing); the Windows patch does not apply");
        }

        if (IsBluerGated(manifest))
        {
            return;
        }

        var lines = File.ReadAllLines(manifest).ToList();
        var dependencyIndex = lines.FindIndex(line => line.Trim() == BleManifestDependencyLine);
        if (dependencyIndex < 0)
        {
            throw new ProvisionException(
                "the plaude source changed; the Windows bluer dependency gate no longer applies, so the build would be wrong");
        }

        lines.RemoveAt(dependencyIndex);
        lines.Add(string.Empty);
        lines.Add(BleManifestPatchedMarker);
        lines.Add(BleManifestDependencyLine);
        File.WriteAllLines(manifest, lines);
    }

    private static bool IsPatched(string file) =>
        File.Exists(file) && File.ReadAllText(file).Contains(StubMarker, StringComparison.Ordinal);

    private static bool IsBluerGated(string manifest) =>
        File.Exists(manifest) && File.ReadAllText(manifest).Contains(BleManifestPatchedMarker, StringComparison.Ordinal);

    /// <summary>
    /// Builds <c>plaude.exe</c> when the build output is missing and returns its
    /// path. <c>--no-default-features</c> drops the transcribe/llm/diarize
    /// features; <c>-p plaude-cli</c> builds only the CLI crate.
    /// </summary>
    private string BuildBinary(string sourceDir, string cargo)
    {
        var binary = Path.Combine(sourceDir, "target", "release", "plaude.exe");
        if (File.Exists(binary))
        {
            _milestone("plaude build found (reusing) ...");
            return binary;
        }

        _milestone("building plaude (first build compiles ~250 crates, a few minutes) ...");
        var (rc, output) = _runner(
            [cargo, "build", "--manifest-path", Path.Combine(sourceDir, "Cargo.toml"),
             "--release", "--no-default-features", "-p", "plaude-cli"],
            RustEnvironment(Path.Combine(BuildArea, "rust")),
            BuildTimeoutMs);
        if (rc != 0 || !File.Exists(binary))
        {
            throw new ProvisionException($"the plaude build failed: {Tail(output)}");
        }

        _milestone("plaude built.");
        return binary;
    }

    private void Install(string binary)
    {
        Provisioner.DeleteDirectoryTree(ToolDir); // a partial install from a failed attempt
        Directory.CreateDirectory(ToolDir);
        File.Copy(binary, Path.Combine(ToolDir, "plaude.exe"));
        var manifest = new Dictionary<string, object?>
        {
            ["tool"] = Tools.Plaud.Name,
            ["version"] = Branch,
            ["source"] = $"build:{Branch} --no-default-features",
            ["installed_at"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        };
        File.WriteAllText(
            Path.Combine(ToolDir, "manifest.json"),
            JsonSerializer.Serialize(manifest, Provisioner.IndentedJsonOptions) + "\n");
        _milestone("plaude installed.");
    }

    private static string Tail(string output, int maxChars = 500)
    {
        var text = output.Trim();
        return text.Length <= maxChars ? text : "..." + text[^maxChars..];
    }
}
