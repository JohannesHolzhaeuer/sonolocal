"""Check and provision the required local tools.

Layout inside the user-chosen base directory (``%APPDATA%\\transcribe`` by
default, or the current directory, or any custom directory)::

    <base>/
      environment.json          # doctor state (state.py)
      tools/
        whisper/<extracted>     # binaries live here (bin/ dir for builds)
        llama/<extracted>

Files needed to *build* anything (source checkouts, archives, build trees)
only ever go into the build area in ``%TEMP%`` (``TEMP/transcribe`` on
Windows), never into the base directory or the current directory.
"""

from __future__ import annotations

import hashlib
import json
import os
import shutil
import tarfile
import urllib.error
import urllib.request
import zipfile
from collections.abc import Callable, Iterable, Sequence
from dataclasses import dataclass, field
from datetime import UTC, datetime
from pathlib import Path

from transcribe import __version__
from transcribe.doctor.state import load_state, save_state, state_is_current
from transcribe.doctor.tools import ToolSpec, select_asset

#: ``cmd -> (returncode, stdout)`` for external commands (git, cmake, ...).
Runner = Callable[[Sequence[str]], tuple[int, str]]

USER_AGENT = f"transcribe/{__version__}"
_CHUNK = 1 << 16


class ProvisionError(RuntimeError):
    """A tool could not be checked, downloaded or built."""


@dataclass
class ToolStatus:
    """Outcome of checking/provisioning one tool."""

    spec: ToolSpec
    ok: bool
    path: str | None = None  # binary path relative to the base directory
    version: str | None = None
    detail: str = ""
    #: (action, size hint) planned by a dry-run, e.g. ("download", "48.3 MB")
    plan: tuple[str, str] | None = field(default=None)

    def describe(self) -> str:
        mark = "OK " if self.ok else "FAIL"
        where = f" -> {self.path}" if self.path else ""
        detail = f" - {self.detail}" if self.detail else ""
        return f"[{mark}] {self.spec.name} {self.version or ''}{where}{detail}"


def default_build_area() -> Path:
    """``%TEMP%/transcribe`` on Windows, ``$TMPDIR``/``/tmp`` elsewhere."""
    root = os.environ.get("TEMP") or os.environ.get("TMPDIR") or "/tmp"
    return Path(root) / "transcribe"


def extract_archive(archive: str | Path, dest: str | Path) -> None:
    """Extract a .zip / .tar.gz into ``dest`` (skips path-traversal entries)."""
    dest_path = Path(dest)
    archive_path = Path(archive)
    if archive_path.name.lower().endswith(".zip"):
        with zipfile.ZipFile(archive_path) as zf:
            for member in zf.namelist():
                target = (dest_path / member).resolve()
                if not str(target).startswith(str(dest_path.resolve())):
                    continue
                zf.extract(member, dest_path)
    elif archive_path.name.lower().endswith((".tar.gz", ".tgz")):
        with tarfile.open(archive_path) as tf:
            for member in tf.getmembers():
                target = (dest_path / member.name).resolve()
                if not str(target).startswith(str(dest_path.resolve())):
                    continue
                tf.extract(member, dest_path, filter="data")
    else:
        raise ProvisionError(f"unsupported archive type: {archive_path.name}")


def find_binary(root: str | Path, names: Iterable[str]) -> Path | None:
    """First executable under ``root`` whose base name is in ``names``."""
    wanted = set(names)
    for dirpath, _dirnames, filenames in os.walk(root):
        for filename in sorted(filenames):
            stem, ext = os.path.splitext(filename)
            if stem not in wanted:
                continue
            full = Path(dirpath) / filename
            if ext.lower() in (".exe", ".bat", ".cmd"):
                return full
            if ext == "" and os.access(full, os.X_OK):
                return full
    return None


def _default_fetch_json(url: str) -> dict:
    request = urllib.request.Request(
        url, headers={"User-Agent": USER_AGENT, "Accept": "application/vnd.github+json"}
    )
    with urllib.request.urlopen(request, timeout=60) as response:
        return json.load(response)


def _default_download(url: str, dest: Path, progress: Callable[[int], None] | None = None) -> str:
    """Stream ``url`` to ``dest``, returning the SHA-256 hex digest."""
    request = urllib.request.Request(url, headers={"User-Agent": USER_AGENT})
    digest = hashlib.sha256()
    total = 0
    with urllib.request.urlopen(request, timeout=600) as response:
        with open(dest, "wb") as handle:
            while chunk := response.read(_CHUNK):
                handle.write(chunk)
                digest.update(chunk)
                total += len(chunk)
                if progress:
                    progress(total)
    return digest.hexdigest()


@dataclass
class Provisioner:
    """Checks and provisions tools into a base directory.

    All I/O dependencies (release lookup, downloads, external commands) are
    injectable so the whole flow is unit-testable offline.
    """

    base_dir: str | Path
    build_area: str | Path | None = None  # default: %TEMP%/transcribe
    fetch_json: Callable[[str], dict] | None = None
    download_file: Callable[[str, Path, Callable[[int], None] | None], str] | None = None
    runner: Runner | None = None
    #: human-readable milestone lines ("downloading ...", "building ...")
    milestone: Callable[[str], None] = print

    def __post_init__(self) -> None:
        self.base_dir = Path(self.base_dir)
        self.build_area = Path(self.build_area) if self.build_area else default_build_area()

    # -- locations ---------------------------------------------------------
    @property
    def state_path(self) -> Path:
        from transcribe.doctor.state import state_file

        return state_file(self.base_dir)

    def tool_dir(self, spec: ToolSpec) -> Path:
        return self.base_dir / "tools" / spec.name

    # -- checks ------------------------------------------------------------
    def check(self, spec: ToolSpec) -> ToolStatus:
        """Check whether ``spec`` is already provisioned in the base dir."""
        tool_dir = self.tool_dir(spec)
        manifest_path = tool_dir / "manifest.json"
        if not manifest_path.is_file():
            return ToolStatus(spec=spec, ok=False, detail="not installed")
        try:
            with open(manifest_path, encoding="utf-8") as handle:
                manifest = json.load(handle)
        except (OSError, ValueError):
            return ToolStatus(spec=spec, ok=False, detail="manifest unreadable")
        binary = find_binary(tool_dir, spec.binary_names)
        if binary is None:
            return ToolStatus(spec=spec, ok=False, detail="binary missing")
        return ToolStatus(
            spec=spec,
            ok=True,
            path=binary.relative_to(self.base_dir).as_posix(),
            version=str(manifest.get("version", "?")),
        )

    def check_all(self, specs: Sequence[ToolSpec]) -> list[ToolStatus]:
        return [self.check(spec) for spec in specs]

    def environment_ready(self) -> bool:
        """True when the recorded state is complete and all binaries exist."""
        state = load_state(self.base_dir)
        if state is None:
            return False
        return state_is_current(state, self.base_dir)

    # -- releases ----------------------------------------------------------
    def _releases(self, spec: ToolSpec) -> list[dict]:
        """Recent non-draft releases of the tool's repo, newest first."""
        fetch = self.fetch_json or _default_fetch_json
        try:
            releases = fetch(spec.releases_api())
        except (urllib.error.URLError, OSError, ValueError) as exc:
            raise ProvisionError(f"could not fetch {spec.name} releases: {exc}") from exc
        if not isinstance(releases, list):
            raise ProvisionError(f"unexpected releases payload for {spec.name}")
        valid = [
            r for r in releases if isinstance(r, dict) and not r.get("draft") and r.get("tag_name")
        ]
        if not valid:
            raise ProvisionError(f"no usable releases found for {spec.name}")
        return valid

    def find_release_and_asset(
        self, spec: ToolSpec, backend: str, os_name: str, arch: str
    ) -> tuple[dict, str | None]:
        """Newest release with a prebuilt asset for the given backend/os/arch.

        Returns ``(release, asset_name)``; ``asset_name`` is ``None`` when no
        release ships a matching binary (caller then builds from source).
        Note that version tags (e.g. ``v1.9.5``) may carry no assets at all -
        the prebuilts live in the ``b<build>`` releases - so every recent
        release is scanned, newest first.
        """
        releases = self._releases(spec)
        for release in releases:
            names = [a.get("name", "") for a in release.get("assets", []) if isinstance(a, dict)]
            asset = select_asset(names, backend, os_name, arch)
            if asset is not None:
                return release, asset
        return releases[0], None

    @staticmethod
    def asset_url(release: dict, asset_name: str) -> str:
        for asset in release.get("assets", []):
            if asset.get("name") == asset_name:
                return str(asset["browser_download_url"])
        raise ProvisionError(f"asset {asset_name!r} not in release")

    # -- provisioning --------------------------------------------------------
    def plan(self, spec: ToolSpec, backend: str, os_name: str, arch: str) -> tuple[str, str] | None:
        """What would be done for a missing tool (dry-run), e.g. ('download', '48.3 MB')."""
        release, asset = self.find_release_and_asset(spec, backend, os_name, arch)
        if asset is None:
            return ("build from source", "requires git + cmake + a C compiler")
        for entry in release.get("assets", []):
            if entry.get("name") == asset:
                return ("download", _human_size(int(entry.get("size", 0))))
        return ("download", "?")

    def ensure(
        self,
        spec: ToolSpec,
        backend: str,
        os_name: str,
        arch: str,
        dry_run: bool = False,
    ) -> ToolStatus:
        """Make sure ``spec`` is installed; download prebuilt or build source."""
        status = self.check(spec)
        if status.ok:
            return status
        if dry_run:
            return ToolStatus(
                spec=spec, ok=False, detail="planned", plan=self.plan(spec, backend, os_name, arch)
            )
        try:
            self._install(spec, backend, os_name, arch)
        except ProvisionError as exc:
            return ToolStatus(spec=spec, ok=False, detail=str(exc))
        return self.check(spec)

    def _install(self, spec: ToolSpec, backend: str, os_name: str, arch: str) -> None:
        release, asset = self.find_release_and_asset(spec, backend, os_name, arch)
        tag = str(release["tag_name"])
        if asset is not None:
            self._install_prebuilt(spec, tag, asset, release, backend)
        else:
            # no matching prebuilt binary: build this tag from source
            self._install_source(spec, tag, backend)

    def _install_prebuilt(
        self, spec: ToolSpec, tag: str, asset: str, release: dict, backend: str
    ) -> None:
        self.build_area.mkdir(parents=True, exist_ok=True)
        archive_path = self.build_area / asset
        url = self.asset_url(release, asset)
        download = self.download_file or _default_download
        self.milestone(f"downloading {asset} ...")
        sha256 = download(url, archive_path, None)
        tool_dir = self.tool_dir(spec)
        if tool_dir.exists():
            shutil.rmtree(tool_dir)
        tool_dir.mkdir(parents=True)
        self.milestone(f"extracting {asset} ...")
        extract_archive(archive_path, tool_dir)
        binary = find_binary(tool_dir, spec.binary_names)
        if binary is None:
            raise ProvisionError(f"binary {spec.binary_names} not found in {asset}")
        self._write_manifest(
            spec, tool_dir, version=tag, source=f"release:{asset}", sha256=sha256, backend=backend
        )
        try:
            archive_path.unlink()
        except OSError:
            pass
        self.milestone(f"{spec.name} {tag} installed.")

    def _install_source(self, spec: ToolSpec, tag: str, backend: str) -> None:
        runner = self.runner
        if runner is None:
            from transcribe.doctor.system_info import _default_runner

            runner = _default_runner
        if shutil.which("git") is None or shutil.which("cmake") is None:
            raise ProvisionError(
                f"no prebuilt asset for {spec.name} ({backend}); building from source "
                "requires git and cmake to be installed"
            )
        src = self.build_area / spec.build_dir
        if src.exists():
            shutil.rmtree(src)
        self.build_area.mkdir(parents=True, exist_ok=True)
        self.milestone(f"cloning {spec.repo} ({tag}) into {self.build_area} ...")
        rc, out = runner(
            [
                "git",
                "clone",
                "--depth",
                "1",
                "--branch",
                tag,
                f"https://github.com/{spec.repo}.git",
                str(src),
            ]
        )
        if rc != 0:
            raise ProvisionError(f"git clone failed: {out.strip() or 'no output'}")
        build = src / "build"
        flags = ["-DCMAKE_BUILD_TYPE=Release"]
        if backend == "cuda":
            flags.append("-DGGML_CUDA=ON")
        elif backend == "vulkan":
            flags.append("-DGGML_VULKAN=ON")
        self.milestone(f"configuring {spec.name} ({backend}) ...")
        rc, out = runner(["cmake", "-S", str(src), "-B", str(build), *flags])
        if rc != 0:
            raise ProvisionError(f"cmake configure failed: {out.strip()[-500:]}")
        self.milestone(f"building {spec.name} (this can take a while) ...")
        rc, out = runner(["cmake", "--build", str(build), "--config", "Release", "-j"])
        if rc != 0:
            raise ProvisionError(f"build failed: {out.strip()[-500:]}")
        binary = find_binary(build, spec.binary_names)
        if binary is None:
            raise ProvisionError(f"binary {spec.binary_names} not found in build output")
        # Ship the whole folder containing the binary (DLLs, libs).
        self._copy_binary_dir(spec, binary)
        self._write_manifest(
            spec,
            self.tool_dir(spec),
            version=f"src-{tag}",
            source=f"build:{backend}",
            sha256=None,
            backend=backend,
        )
        self.milestone(f"{spec.name} {tag} built from source.")

    def _copy_binary_dir(self, spec: ToolSpec, binary: Path) -> None:
        source_dir = binary.parent if binary.parent.name == "bin" else binary.parent
        tool_dir = self.tool_dir(spec)
        if tool_dir.exists():
            shutil.rmtree(tool_dir)
        shutil.copytree(source_dir, tool_dir, ignore=shutil.ignore_patterns("*.pdb", "*.ilk"))

    def _write_manifest(
        self,
        spec: ToolSpec,
        tool_dir: Path,
        version: str,
        source: str,
        sha256: str | None,
        backend: str,
    ) -> None:
        manifest = {
            "tool": spec.name,
            "version": version,
            "source": source,
            "backend": backend,
            "sha256": sha256,
            "installed_at": datetime.now(UTC).isoformat(timespec="seconds"),
        }
        with open(tool_dir / "manifest.json", "w", encoding="utf-8") as handle:
            json.dump(manifest, handle, indent=2)
            handle.write("\n")

    # -- persistence ---------------------------------------------------------
    def record_environment(self, backend: str, statuses: Sequence[ToolStatus]) -> dict:
        """Persist environment.json for the given (successful) statuses."""
        tools = {}
        for status in statuses:
            if status.ok and status.path:
                tools[status.spec.name] = {
                    "binary": status.path,
                    "version": status.version or "",
                }
        return save_state(self.base_dir, backend, tools)


def _human_size(num_bytes: int) -> str:
    value = float(num_bytes)
    for unit in ("B", "KB", "MB"):
        if value < 1024:
            return f"{value:.1f} {unit}" if unit != "B" else f"{int(value)} B"
        value /= 1024
    return f"{value:.1f} GB"
