# AGENTS.md

Guidance for AI coding agents (and humans) working in this repository.

## Project overview

`transcribe` is a **command line tool** that reads audio files from a local
path (or a cloud storage location), transcribes them **locally with Whisper**,
and summarizes the result **locally with a Llama model**. Nothing leaves the
machine.

Distribution & self-provisioning design:

* The tool ships as an **`exe`** placed in a directory the user chooses
  (`%APPDATA%`, current directory, or any custom directory).
* On **first start** it checks whether all needed tools are available and
  downloads or builds the missing ones (Whisper with GPU support, a Llama
  runtime, ...).
* Files needed to **build** anything go into **`%TEMP%`** only.
* At runtime it uses **system-specific binaries/builds**: NVIDIA (CUDA) or
  Vulkan when a compatible GPU is present, CPU otherwise.
* It **recommends models per system** (e.g. one set for < 16 GB RAM, another
  for < 32 GB RAM) and offers a variety of models with estimated execution
  time and RAM usage.

**First implementation step:** the requirement check and provisioning
("doctor", `transcribe doctor`) — detect the system, verify what is
installed, and download/build the missing tools, then recommend models.
Everything else (using the tools) comes in later steps.

## Repository layout

```
.
├── pyproject.toml                 # packaging + pytest/coverage + ruff config (version source of truth)
├── package.json                   # dev-only commitlint tooling
├── commitlint.config.ts           # Conventional Commits rules
├── build.py                       # builds/validates dist/transcribe-v<version>-source.zip (stdlib only)
├── build/                         # build tooling (stdlib only)
│   └── sync_version.py            # mirror pyproject version into src/transcribe/version.py
├── src/transcribe/                # the CLI package
│   ├── __init__.py                # exposes __version__
│   ├── version.py                 # runtime version mirror (release-please-managed)
│   ├── cli.py                     # argparse entry point (--version, doctor, plaud list/download)
│   ├── doctor/                    # requirement check + provisioning ("doctor")
│       ├── doctor.py              # run_doctor flow, prompts, exit codes
│       ├── system_info.py         # OS/CPU/RAM/GPU detection
│       ├── backends.py            # cuda/vulkan/cpu backend selection
│       ├── tools.py               # ToolSpec (whisper/llama) + prebuilt asset matching
│       ├── provisioner.py         # check / download / build from source
│       ├── state.py               # environment.json (atomic writes)
│       └── models.py              # model catalog + per-system recommendations
│   └── plaud/                     # Plaud Note access via the external plaude CLI
│       ├── client.py              # plaude invocations, JSON parsing, exit-code mapping
│       ├── plaud.py               # `transcribe plaud list`/`download` flows
│       └── state.py               # plaud.json (recordings dir, first-run prompt)
├── tests/                         # pytest suite (imports the package from src/)
└── .github/                       # workflows, release-please, dependabot
```

## Golden rules

1. **Keep testable logic plain.** Anything unit-testable belongs in modules
   that import without CUDA/Vulkan/Whisper/llama installed. Heavy local
   tooling is provisioned at runtime and is never a mandatory import
   dependency.
2. **Local-only.** Transcription and summarization never call cloud APIs. No
   audio or transcript may leave the machine.
3. **Downloads go to the user-chosen directory; build scratch goes to
   `%TEMP%`.** Never drop build files into the working directory or the repo.
4. **Do not hand-edit the version.** `pyproject.toml` (`[project].version`)
   is the release-please source of truth; `src/transcribe/version.py` is the
   runtime mirror, kept in sync by `build/sync_version.py` and by
   release-please via the `# x-release-please-version` marker. Run
   `python build/sync_version.py --check` if unsure.
5. **`dist/` is build output only.** It is gitignored and never committed;
   it is produced by `build.py` and CI.

## How to build

```bash
python build.py            # creates/validates dist/transcribe-v<version>-source.zip
python build/sync_version.py --check
```

`build.py` zips the repository root (minus `.git`, `dist/`, `node_modules/`,
caches), asserts the archive ROOT holds `pyproject.toml`, `src/`, `README.md`
and `LICENSE`, and that no VCS/build content leaked in. (Later, the release
artifact becomes the PyInstaller `transcribe.exe`.)

## How to test & lint

```bash
pip install -e ".[dev]"
ruff check src tests build build.py
ruff format --check src tests build build.py
pytest
pytest --cov --cov-report=term-missing   # optional: coverage locally
```

CI additionally uploads `coverage.xml` to Codecov (token/OIDC, see
`CONTRIBUTING.md`). Coverage is a merge gate:
`[tool.coverage.report].fail_under = 90` makes `pytest --cov` fail below 90 %,
and `codecov.yml` requires no decrease vs. the base branch (project) plus
coverage of new lines (patch).

## Commit & release conventions

- Commits and PR titles **must** follow
  [Conventional Commits](https://www.conventionalcommits.org/) (`feat:`,
  `fix:`, `chore:`, `ci:`, `docs:`, `refactor:`, `test:`…), enforced by
  commitlint. Run locally with `npm ci && npx commitlint --from main --to HEAD`.
- One feature per PR, **squash-merge only** into `main`; never push to `main`.
- `feat:` → minor bump, `fix:` → patch bump, `feat!:`/`BREAKING CHANGE:` →
  major.
- Every PR/push runs `ci.yml`: ruff lint/format, `pytest` with coverage
  uploaded to Codecov, `build/sync_version.py --check`, `python build.py` with
  ROOT-level artifact validation, and an installed-CLI smoke test.
- Merging the release-please PR into `main` bumps the version. Release-please
  is configured not to create the GitHub release itself; `release-please.yml`
  detects the new version, and `release-artifact.yml` creates a **draft**
  release, uploads the built source archive, and then publishes it (releases
  are immutable, so assets cannot be added later).

## When adding a feature

1. Put pure logic in `src/transcribe/` (plain, importable modules) and add
   tests in `tests/`.
2. Provisioned local tooling (whisper/llama) is invoked via subprocess/env at
   runtime, never imported as a hard dependency.
3. Update `README.md` (and `CHANGELOG.md` via the conventional commit).
4. Use a Conventional Commit message.
