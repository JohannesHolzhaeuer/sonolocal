"""The ``doctor`` flow: check the environment and set up what is missing.

This module glues together detection (:mod:`system_info`), backend
selection (:mod:`backends`), provisioning (:mod:`provisioner`) and model
recommendation (:mod:`models`) into the user-facing command. All
interactive input and all output go through injectable callables so the
whole flow is testable.
"""

from __future__ import annotations

import os
from collections.abc import Callable
from dataclasses import dataclass
from pathlib import Path

from transcribe.doctor.backends import BackendError, pick_backend
from transcribe.doctor.models import catalog, recommend
from transcribe.doctor.provisioner import Provisioner, ToolStatus
from transcribe.doctor.state import load_state, state_is_current
from transcribe.doctor.system_info import SystemInfo, detect_system
from transcribe.doctor.tools import TOOLS

InputFn = Callable[[str], str]
PrintFn = Callable[..., None]


class DoctorError(RuntimeError):
    """Fatal doctor error (bad arguments, unreadable environment)."""


@dataclass
class DoctorArgs:
    """Normalized ``transcribe doctor`` arguments."""

    dir: str | None = None
    backend: str = "auto"
    check_only: bool = False
    dry_run: bool = False
    assume_yes: bool = False


def _is_windows() -> bool:
    return os.name == "nt"


def default_base_dir() -> Path:
    """``%APPDATA%\\transcribe`` on Windows, ``$XDG_DATA_HOME`` (or
    ``~/.local/share``) elsewhere."""
    home = Path(os.path.expanduser("~"))
    if _is_windows():
        root = Path(os.environ.get("APPDATA", str(home / "AppData" / "Roaming")))
    else:
        root = Path(os.environ.get("XDG_DATA_HOME", str(home / ".local" / "share")))
    return root / "transcribe"


def resolve_base_dir(
    args: DoctorArgs,
    print_fn: PrintFn = print,
    input_fn: InputFn | None = None,
) -> Path:
    """Decide the base directory: explicit flag > existing state > prompt.

    On first run (no state anywhere) the user picks between the default
    location, the current directory, and a custom path. When there is no
    interactive input available (piped stdin, ``--check``, ...), the
    default location is used without asking.
    """
    if args.dir:
        return Path(args.dir).expanduser()
    default = default_base_dir()
    if state_is_current(load_state(default) or {}, default):
        return default
    if input_fn is None or args.check_only:
        return default
    print_fn("Where should transcribe keep its tools and models?")
    print_fn(f"  1) {default} (default)")
    print_fn(f"  2) current directory ({Path.cwd()})")
    print_fn("  3) custom directory")
    while True:
        try:
            choice = input_fn("Choose [1]: ").strip()
        except (EOFError, OSError):
            print_fn("No interactive input; using the default location.")
            return default
        if choice in ("", "1"):
            return default
        if choice == "2":
            return Path.cwd()
        if choice == "3":
            try:
                custom = input_fn("Enter directory path: ").strip()
            except (EOFError, OSError):
                return default
            if custom:
                return Path(custom).expanduser()
            continue
        print_fn("Invalid choice; enter 1, 2 or 3.")


def run_doctor(
    args: DoctorArgs,
    print_fn: PrintFn = print,
    input_fn: InputFn | None = None,
    system: SystemInfo | None = None,
    provisioner: Provisioner | None = None,
) -> int:
    """Run the full doctor flow; returns the process exit code."""
    base_dir = resolve_base_dir(args, print_fn, input_fn)
    host = system or detect_system()
    try:
        backend = pick_backend(host, None if args.backend == "auto" else args.backend)
    except BackendError as exc:
        raise DoctorError(str(exc)) from exc

    print_fn("System:")
    for line in host.describe().splitlines():
        print_fn(f"  {line}")
    print_fn(f"Backend:   {backend}")
    print_fn(f"Location:  {base_dir}")
    print_fn("")

    prov = provisioner or Provisioner(base_dir, milestone=print_fn)
    statuses = prov.check_all(TOOLS)
    print_fn("Requirements:")
    for status in statuses:
        print_fn(f"  {status.describe()}")
    if all(s.ok for s in statuses):
        print_fn("\nEnvironment ready - nothing to do.")
        _print_recommendations(host, backend, print_fn)
        return 0

    missing = [s for s in statuses if not s.ok]
    if args.check_only:
        print_fn(f"\n{len(missing)} tool(s) missing; re-run without --check to set them up.")
        return 1
    if args.dry_run:
        print_fn("\nPlan (dry run, nothing downloaded or built):")
        for status in missing:
            plan = prov.plan(status.spec, backend, host.os_name, host.arch)
            action, hint = plan or ("unknown", "")
            print_fn(f"  {status.spec.name}: {action} ({hint})")
        return 0

    # -- interactive confirmation -------------------------------------------
    if not args.assume_yes:
        print_fn(f"\nWill download/build {len(missing)} tool(s) into:\n  {base_dir}")
        print_fn("(files needed for building go to the temp area, not this directory)")
        if input_fn is None:
            print_fn("No interactive input; aborting. Use --yes to skip this prompt.")
            return 1
        try:
            answer = input_fn("Continue? [y/N]: ").strip().lower()
        except (EOFError, OSError):
            print_fn("Aborted (no confirmation).")
            return 1
        if answer not in ("y", "yes"):
            print_fn("Aborted.")
            return 1

    results: list[ToolStatus] = []
    for status in missing:
        results.append(prov.ensure(status.spec, backend, host.os_name, host.arch))
    for status in results:
        print_fn(f"  {status.describe()}")
    ok = all(s.ok for s in results)
    if ok:
        prov.record_environment(backend, statuses + results)
        print_fn(f"\nEnvironment ready at {base_dir}")
    else:
        print_fn("\nSome tools could not be set up; see details above.")
    _print_recommendations(host, backend, print_fn)
    return 0 if ok else 1


def _print_recommendations(host: SystemInfo, backend: str, print_fn: PrintFn) -> None:
    rec = recommend(host, backend)
    print_fn("")
    print_fn("Recommended models for this machine:")
    print_fn(f"  whisper: {rec.whisper.name}  ({rec.whisper.estimate(backend)})")
    print_fn(f"  llama:   {rec.llama.name}  ({rec.llama.estimate(backend)})")
    print_fn(f"  why:     {rec.reason}")
    print_fn("")
    for line in catalog():
        print_fn(f"  {line}")
