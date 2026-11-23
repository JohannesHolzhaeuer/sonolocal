"""Keep the runtime version in `src/transcribe/version.py` in sync with pyproject.toml.

`pyproject.toml` is the single source of truth for `release-please` (the
`python` release type bumps `[project].version` on release). The runtime
version - the string and tuple in `src/transcribe/version.py`, imported by
`transcribe/__init__.py` and `transcribe/cli.py` - must match. This script
rewrites `src/transcribe/version.py` from `pyproject.toml` so a release can't
drift.

Usage::

    python build/sync_version.py --check   # exit 1 if out of sync (CI)
    python build/sync_version.py            # rewrite src/transcribe/version.py

The update keeps the ``# x-release-please-version`` marker (release-please also
writes to files carrying that marker) so both mechanisms agree.
"""

from __future__ import annotations

import argparse
import os
import re
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
PYPROJECT = os.path.join(ROOT, "pyproject.toml")
VERSION_FILE = os.path.join(ROOT, "src", "transcribe", "version.py")

_VERSION_RE = re.compile(r'^version\s*=\s*"([^"]+)"\s*$', re.M)

#: Written to src/transcribe/version.py (kept short here so ruff E501 passes).
VERSION_TUPLE_LINE = (
    "VERSION_TUPLE: tuple[int, int, int] = tuple(int(part) for part in "
    '__version__.split("."))  # type: ignore[assignment]'
)

VERSION_HEADER = '''"""Single source of truth for the runtime version.

`pyproject.toml` (`[project].version`) is the release-please source of truth;
this module is the runtime mirror exposed as `transcribe.__version__`.

release-please keeps this file in sync: it rewrites `__version__` (the
`# x-release-please-version` marker below defines the replace target) when a
release PR is created. `build/sync_version.py` performs the same rewrite and
verifies the sync in CI. Do not hand-edit the value.
"""

from __future__ import annotations

__version__ = "{version}"  # x-release-please-version

#: ``(major, minor, patch)`` tuple for programmatic comparison.
{version_tuple_line}
'''


def read_pyproject_version() -> str | None:
    with open(PYPROJECT, encoding="utf-8") as handle:
        match = _VERSION_RE.search(handle.read())
    return match.group(1) if match else None


def read_version_file() -> str | None:
    with open(VERSION_FILE, encoding="utf-8") as handle:
        match = re.search(r'__version__\s*=\s*"([^"]+)"', handle.read())
    return match.group(1) if match else None


def write_version_file(version: str) -> None:
    with open(VERSION_FILE, "w", encoding="utf-8", newline="\n") as handle:
        handle.write(VERSION_HEADER.format(version=version, version_tuple_line=VERSION_TUPLE_LINE))


def main(argv: list[str] | None = None) -> int:
    args = argparse.ArgumentParser(description=__doc__)
    args.add_argument(
        "--check", action="store_true", help="verify sync and exit non-zero otherwise"
    )
    opts = args.parse_args(argv)

    version = read_pyproject_version()
    if not version:
        print("ERROR: no version found in pyproject.toml", file=sys.stderr)
        return 1
    current = read_version_file()
    if opts.check:
        if current != version:
            print(
                f"ERROR: src/transcribe/version.py is {current!r}, expected "
                f"{version!r} from pyproject.toml. Run `python build/sync_version.py`.",
                file=sys.stderr,
            )
            return 1
        print(f"OK: src/transcribe/version.py is in sync ({version}).")
        return 0
    if current != version:
        write_version_file(version)
        print(f"Updated src/transcribe/version.py {current!r} -> {version!r}")
    else:
        print(f"src/transcribe/version.py already in sync ({version}).")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
