"""Single source of truth for the runtime version.

`pyproject.toml` (`[project].version`) is the release-please source of truth;
this module is the runtime mirror exposed as `transcribe.__version__`.

release-please keeps this file in sync: it rewrites `__version__` (the
`# x-release-please-version` marker below defines the replace target) when a
release PR is created. `build/sync_version.py` performs the same rewrite and
verifies the sync in CI. Do not hand-edit the value.
"""

from __future__ import annotations

__version__ = "0.2.0"  # x-release-please-version

#: ``(major, minor, patch)`` tuple for programmatic comparison.
VERSION_TUPLE: tuple[int, int, int] = tuple(int(part) for part in __version__.split("."))  # type: ignore[assignment]
