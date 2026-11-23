"""Build the transcribe source archive.

Creates ``dist/transcribe-v<version>-source.zip`` from the repository root,
excluding VCS metadata, build output, and tool caches. CI uses the archive
for ROOT-level artifact validation, and ``release-artifact.yml`` attaches it
to the GitHub Release (the real distribution artifact - a PyInstaller-built
``transcribe.exe`` - replaces it once the tool is implemented).

Pure stdlib only (os, re, zipfile, argparse). No third-party dependencies.

Usage::

    python build.py            # build dist/transcribe-v<version>-source.zip
"""

from __future__ import annotations

import argparse
import os
import re
import zipfile

HERE = os.path.dirname(os.path.abspath(__file__))

EXCLUDE_DIRS = {
    ".git",
    ".github",  # kept out of the source archive: CI config is not user-facing
    ".venv",
    "venv",
    "dist",
    "node_modules",
    "__pycache__",
    ".pytest_cache",
    ".ruff_cache",
    ".mypy_cache",
    ".eggs",
    ".vs",
}
EXCLUDE_FILES = {".DS_Store", "Thumbs.db", ".coverage", "coverage.xml"}
EXCLUDE_SUFFIXES = (".pyc", ".pyo")

_VERSION_RE = re.compile(r'^version\s*=\s*"([^"]+)"\s*$', re.M)


def read_version() -> str:
    with open(os.path.join(HERE, "pyproject.toml"), encoding="utf-8") as handle:
        match = _VERSION_RE.search(handle.read())
    if not match:
        raise SystemExit("ERROR: no version found in pyproject.toml")
    return match.group(1)


def _should_skip(name: str, is_dir: bool) -> bool:
    if is_dir:
        return name in EXCLUDE_DIRS or name.endswith(".egg-info")
    return name in EXCLUDE_FILES or name.endswith(EXCLUDE_SUFFIXES)


def build_zip(version: str, out_path: str | None = None) -> str:
    """Zip the repository root (minus build tooling/VCS) into ``out_path``."""
    if out_path is None:
        out_path = os.path.join(HERE, "dist", f"transcribe-v{version}-source.zip")
    if os.path.exists(out_path):
        os.remove(out_path)
    os.makedirs(os.path.dirname(out_path), exist_ok=True)

    with zipfile.ZipFile(out_path, "w", compression=zipfile.ZIP_DEFLATED) as zf:
        for root, dirs, files in os.walk(HERE):
            dirs[:] = [d for d in dirs if not _should_skip(d, True)]
            for name in files:
                if _should_skip(name, False):
                    continue
                full = os.path.join(root, name)
                arcname = os.path.relpath(full, HERE)
                zf.write(full, arcname)

    size = os.path.getsize(out_path)
    print(f"Wrote {out_path} ({size} bytes)")

    with zipfile.ZipFile(out_path) as zf:
        names = zf.namelist()
        # ZIP entry names always use "/", regardless of the host platform.
        top = {name.split("/", 1)[0] for name in names}

    # ROOT-level artifact validation: the archive must be the repository root,
    # not a subfolder.
    for required in ("pyproject.toml", "src", "README.md", "LICENSE"):
        assert required in top, f"missing {required} at ZIP ROOT"
    for required in ("src/transcribe/__init__.py", "src/transcribe/version.py"):
        assert required.replace(os.sep, "/") in names, f"missing {required} in ZIP"
    # Excluded content must never leak into the archive.
    for prefix in (".git/", "node_modules/", "dist/"):
        assert not any(n.startswith(prefix) for n in names), f"{prefix} leaked into ZIP"
    print("Verified: pyproject.toml + src/transcribe at ZIP ROOT; no VCS/build leakage.")

    return out_path


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--out", default=None, help="output zip path")
    args = parser.parse_args(argv)
    build_zip(read_version(), args.out)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
