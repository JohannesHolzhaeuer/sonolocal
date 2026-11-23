# Contributing

Thanks for your interest in `transcribe`!

## Development model

* **Trunk-based, one feature per PR.** Every change ships as its own pull
  request and is squash-merged into `main`.
* **Conventional Commits** (https://www.conventionalcommits.org/): `feat:`,
  `fix:`, `chore:`, `ci:`, `docs:`, `refactor:`, `test:`. `feat:` → minor
  bump, `fix:` → patch bump, `feat!:`/`BREAKING CHANGE:` → major.
* Branch name and PR title are given per task in the project's task breakdown.

## Repository layout

| Path | Purpose |
| --- | --- |
| `src/transcribe/` | The CLI package (importable without GPU/local tooling installed). |
| `src/transcribe/version.py` | Runtime version mirror (release-please-managed). |
| `tests/` | pytest suite (imports the package from `src/`). |
| `build.py` | Builds/validates the source archive into `dist/` (stdlib only). |
| `build/` | Build tooling (stdlib only), e.g. `sync_version.py`. |
| `dist/` | Build output only — **gitignored, never committed**. |

## Workflow

1. Create a feature branch off `main` (via GitHub UI or the GitHub MCP server).
2. Keep testable logic in the plain (non-GPU) modules. Anything that can be
   unit-tested without CUDA/Vulkan/Whisper installed belongs there.
3. Add/update tests for any new logic, and update `CHANGELOG.md` and (where
   user-facing) `README.md`.
4. Run `ruff` and `pytest` before pushing:

   ```bash
   pip install -e ".[dev]"
   ruff check src tests build build.py
   ruff format --check src tests build build.py
   pytest
   ```

5. Open a pull request (via the GitHub MCP server), keeping it scoped to that
   single feature. Do not push directly to `main`.

## Hard product constraints

* **Local-only by design.** Transcription and summarization never call cloud
  APIs. No audio or transcript may leave the machine.
* **Downloads go to the user-chosen directory; build scratch goes to `%TEMP%`.**
  The tool must never drop build files into the working directory or the repo.
* **Runtime dependencies are user-provisioned.** pytest/ruff live only in
  CI/dev and are never imported as mandatory runtime dependencies by the CLI.

## CI, branch protection & releases

Every change to this repo goes through the automated gates; `dist/` is
**CI-produced and gitignored** — artifacts are never committed.

* **Required checks** on every PR (branch protection):
  1. `ruff check src tests build build.py` + `ruff format --check` (style),
  2. `pytest` (unit tests, coverage uploaded to **Codecov**),
  3. `python build.py` + **root-level artifact validation** (the source
     archive must contain `pyproject.toml`, `src/`, `README.md` and `LICENSE`
     at the ROOT, never a subfolder) and an installed-CLI smoke test
     (`transcribe --version`). See `.github/workflows/ci.yml`.
  4. **commitlint** — the PR title and every commit must be Conventional
     Commits (`feat:`, `fix:`, `chore:`, `ci:`, `docs:`, `refactor:`,
     `test:`, ...). See `.github/workflows/commitlint.yml` and
     `commitlint.config.ts`. Run it locally with `npm ci && npx commitlint
     --from main --to HEAD`.
* **Development model**: one feature per PR, **squash-merge only** into
  `main`. Never push directly to `main`. PRs are opened via the GitHub MCP
  server on the branch named per the task breakdown.
* **Releases**: merging the release-please PR into `main` bumps the version
  and CHANGELOG. Release-please does not create the GitHub release itself;
  `.github/workflows/release-please.yml` detects the new version and calls
  `.github/workflows/release-artifact.yml`, which creates a **draft** release,
  builds the source archive, uploads it, and then publishes it. The draft
  step is required because this repository uses **immutable releases**: once
  published, assets can no longer be added. (Once the tool exists, the
  release artifact switches to the PyInstaller `transcribe.exe` build; the
  draft/publish machinery stays the same.)
  release-please optionally uses the `holzhaeuer-release` GitHub App
  (repository variable `HOLZHAEUER_RELEASE_APP_ID`, secret
  `HOLZHAEUER_RELEASE_PRIVATE_KEY`).
* **Coverage is a merge gate.** `pytest` runs with `pytest-cov`
  (`[tool.coverage]` in `pyproject.toml`); the `fail_under = 90` floor makes
  the test job fail when total statement coverage drops below 90 %. CI also
  uploads `coverage.xml` to Codecov, whose `codecov.yml` statuses enforce
  `target: auto` with a `0 %` threshold for both the **project** (no decrease
  vs. the base branch) and the **patch** (new/changed lines must be covered).
  Make the `codecov/project` and `codecov/patch` checks **required** in the
  branch-protection rules, otherwise a PR can be merged without them. As this
  is a private repository, add a `CODECOV_TOKEN` repository secret (from the
  repository's Codecov settings). Without a token the workflow falls back to
  GitHub OIDC (requires the Codecov GitHub App); upload failures never fail
  the test job, but the local `fail_under` floor still applies.
* **Single place the version lives**: `pyproject.toml`
  (`[project].version`) is the release-please source of truth; the runtime
  module `src/transcribe/version.py` is kept in sync by release-please (via
  the `# x-release-please-version` marker) and by `build/sync_version.py`.
  Run `python build/sync_version.py --check` in CI on `main`.
