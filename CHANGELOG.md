# Changelog

All notable changes to this project are documented here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and the project uses [SemVer](https://semver.org/).

## [Unreleased]

### Added
- Signed evidence summaries: `bbx keygen --name <you>` creates a private key in `~/.bbx/` and a public key in `.blackbox/keys/`; summaries are then signed (ECDSA P-256, no new dependency). `bbx check` has a `signature` rule (off by default) that requires a signature from a key the merge base already trusts, also for raw logs committed with the change. A summary edited after a trusted key signed it always fails. `bbx verify --summary` shows the signer.

## [0.5.0] - 2026-12-15

Easier to install and to check, and one evidence package per change.

### Added
- `install.sh` (Linux x64, macOS) and `install.ps1` (Windows x64): one-line install of the native binary from a GitHub release, no .NET needed. They check the archive against the release's `SHA256SUMS` and install nothing on a mismatch. `BBX_VERSION`, `BBX_INSTALL_DIR`, and on Windows `BBX_NO_MODIFY_PATH`. CI runs both against the published releases.
- `bbx doctor`: checks that recording works in this project (config, hooks per agent and missing events, hook binary on PATH or at its `--local` path, recorded sessions, hook errors in `errors.log`). Exit code 1 if a check failed.
- `bbx audit`: one evidence package for a change (`--base`, `--head`, `-o`): `index.html` with check findings, requirements traceability, AI/human lines for every changed file, hash chain and anchor verification; `audit.json` (schema 1), `rtm.csv`, and `SHA256SUMS` over the package. Exit code 0 passed, 1 a check or integrity failure, 2 usage error.

### Fixed
- A guard test wrote to this repository's `.blackbox/errors.log` on every test run.

## [0.4.1] - 2026-12-03

### Changed
- The NuGet package ships a plain-Markdown README (`docs/NUGET.md`); nuget.org showed the previous README's HTML as raw text.
- New NuGet package description.

## [0.4.0] - 2026-12-03

This is the release brief v5 called v0.2.0; 0.2.1 and 0.3.0 had already shipped, so it is numbered 0.4.0. Positioning: requirement-to-test traceability for AI-written code.

### Added
- Stop gate: with `guard.stop_gate: "block"` (`bbx init --guard`), a `Stop` whose recorded evidence is STALE or FAILED makes `bbx hook` print `{"decision":"block","reason":"..."}` (exit 0) so the agent runs the tests or explains why not. Off by default; `warn` mode records `GuardWarned` only; `max_blocks_per_change` (default 2) lets the agent through after N blocks since the last passing run (`GuardGaveUp`); `BBX_GUARD=off` turns all guarding off. Fail-open: any error means empty stdout. Blocks show in `timeline` (⛔) and in reports (`Guard: blocked 1×, agent ran tests, VERIFIED`).
- `.blackbox/state/<session>.json`: a cache of the verification state for the gate, updated on each append and rebuilt from the log when it doesn't match. `bbx init` adds `state/` to `.blackbox/.gitignore`.
- Verification state `PARTIAL` for filtered test runs (`--filter`, `-k`, `-t`, `--testNamePattern`); `verification.filtered_runs: "full"` counts them as full runs.

- `bbx check` rebuilt around rules in `config.json`: `fresh` (default fail), `requirement` (warn), `tests` (warn; needs a passing run after the last edit, a touched test file no longer counts) and `unrecorded` (off). New `--head`, `--format text|md|json` (schema 1) and `-o`; exit code 2 for usage errors. `--require-trace` and `--require-tests` still work and make their rules fail.
- Requirement IDs from prompts, branch names and commit messages (`requirements.pattern`, default `[A-Z][A-Z0-9]*-\d+(\.\d+)*`), saved with each prompt even when prompts are hashed or off, and shown in `timeline` and reports.
- Evidence summaries in `.blackbox/summaries/` (written at session end and by `bbx summarize`): prompt-free, for CI. `bbx verify --summary` checks them against their logs. New installs keep `.blackbox/sessions/` out of git and commit summaries instead; existing installs keep committing raw logs.

- `bbx rtm`: requirements traceability matrix (Markdown, CSV with BOM for Excel, JSON), one row per requirement ID with sessions, files, test evidence, weakest verification status and commits, plus AI changes without a requirement.
- `bbx export --format agent-trace`: an Agent Trace 0.1 record (agent-trace.dev) of the lines bbx attributes to recorded agent edits, with bbx's verification state under `metadata["dev.agent-blackbox"]`; validated against the published schema in CI.

- GitHub Action: a sticky flight-report comment on the pull request (check result, sessions, requirement IDs, verification, guard blocks, RTM), the same report in the job summary, a report artifact, `passed` and `report` outputs, and inputs `fail-on-check`, `comment`, `report-artifact`, `rtm`, `head`, `token`. It verifies the downloaded binary against the release's `SHA256SUMS`. Fork pull requests get the job summary only.
- Releases include `SHA256SUMS` for the binaries and the `.vsix`.
- `MarkdownEscape`: repository content in Markdown output (check, RTM, PR comment) is cut to 120 characters, shown as code or neutralized, with `@mentions` broken.

- Reports and timelines mark Stop-gate blocks with ⛔ and gate warnings with ⚠.

### Changed
- `dotnet test` summaries are read in any language (Turkish "Başarılı! - Başarısız: 0, Başarılı: 3, …" included), so test counts and the 0-test rule work on non-English machines.
- When several sessions wrote the same committed content, `bbx check` attributes the change to the last of them.
- Test, build and delete commands are recognized only where a simple command starts with them; `echo dotnet test`, quoted text and heredoc bodies no longer count as test runs.
- `bbx check` no longer works line by line from `bbx blame`; it matches changed files to sessions (exact or likely) and judges the sessions' evidence.
- A passing test run that executed fewer than `verification.min_tests` tests (default 1), including "No test matches the given testcase filter", is no longer counted as verification.
- The golden rule now reads: the recorder never brings the aircraft down; the guard is opt-in, fail-open, and only speaks on Stop.
- Releases attach the VS Code extension (`agent-blackbox-<version>.vsix`) and publish it to the VS Code Marketplace and Open VSX when their tokens are configured.

## [0.3.0] - 2026-11-26

### Added
- Pre-flight guard: `bbx init --guard` installs a `PreToolUse` hook (`bbx guard`) that blocks force pushes, `dotnet ef database drop`, deleting migrations and editing `.blackbox/sessions/`. Rules can be turned off and added under `guard` in `.blackbox/config.json`. A block is recorded and shown in `timeline` and reports. Any error allows the call.
- Experimental adapters for Codex CLI, Cursor and GitHub Copilot CLI: `bbx init --agent codex|cursor|copilot` writes the agent's hook config, and `bbx hook`/`bbx guard --agent <name>` turn its payloads into the records bbx already reads. Codex `apply_patch` edits are recorded per file; a shell result the agent doesn't report is recorded as unknown, never as passed. Built from the agents' hook docs, not yet run against real sessions.
- `bbx blame <file> --json`: the AI-written lines of a file with session, prompt, tool and time, for editors.
- VS Code extension (`vscode/`): marks AI-written lines in the gutter, shows the session and prompt on hover, and the file's AI share in the status bar. Built and tested in a real VS Code in CI; the `.vsix` is a CI artifact.

## [0.2.1] - 2026-11-25

Ships everything listed under 0.2.0. The v0.2.0 tag was pushed during a GitHub outage and its release workflow never ran, so 0.2.0 was never published to NuGet or GitHub Releases. Use 0.2.1.

## [0.2.0] - 2026-11-25 (not published) - 2026-11-25

### Added
- `bbx check`, a CI gate for AI-written code. `--require-trace <regex>` fails when AI lines don't trace to a prompt with a requirement ID ("Untraced AI code: N files (no requirement link)"). `--require-tests` fails when a session changed source without running tests or touching a test file. `--base <ref>` limits the check to lines added since the merge base. Broken hash chains always fail the check.
- GitHub Action (`uses: sayinbrahim/agent-blackbox@v0.2.1`): downloads the native bbx binary for the runner, runs `bbx check` on what the pull request adds, and writes the result to the job summary.
- Chain-head anchoring: `bbx anchor --install-hook` adds a git hook that writes `Blackbox-Head: <session> <seq> sha256:<hash>` trailers for the session logs in each commit, and `bbx verify` fails when a log no longer matches an anchored head, which catches a log rewritten with a fresh, consistent chain.

## [0.1.2] - 2026-11-24

### Fixed
- Background task notifications are no longer counted as prompts. New records store them as `TaskNotification`; older logs are read the same way, so their actions and blamed lines go back to the prompt the user actually typed.
- Prompt numbers in `timeline`, `blame`, `report` and `investigate` are 1, 2, 3 in session order instead of record sequence numbers.
- A resumed session (`claude --continue`), compaction or clear shows as "Session resumed" in its own group instead of under the previous prompt, and belongs to no prompt.

## [0.1.1] - 2026-11-23

First release on nuget.org. The v0.1.0 tag exists, but its publish job failed before anything was uploaded, so 0.1.1 ships everything listed under 0.1.0.

### Fixed
- Release workflow: the publish job now finds the packages and binaries inside the downloaded artifact folders, and the dry run checks that every release file exists.

## [0.1.0] - 2026-11-23

### Added
- Distribution: `dotnet tool install -g AgentBlackbox` (Native AOT per platform, framework-dependent fallback), `dnx AgentBlackbox`, and binaries for win-x64, linux-x64, osx-arm64 and osx-x64 on GitHub Releases.
- `bbx sessions`, `bbx timeline`, `bbx blame`, `bbx report` (HTML and Markdown) and `bbx investigate --commit`.
- Verification freshness (`VERIFIED`, `STALE`, `FAILED`, `UNVERIFIED`) and `dotnet test` count parsing.
- Anomaly detection: failed tool calls, files edited 3+ times, deleted files, source changes without a test run.
- `bbx hook <event>`: records Claude Code hook events (`SessionStart`, `UserPromptSubmit`, `PreToolUse`, `PostToolUse`, `PostToolUseFailure`, `Stop`, `SessionEnd`) into hash-chained JSONL. Always exits 0 and never prints.
- `bbx init` with `--local`, `--private` and `--uninstall`. Merges into existing Claude Code settings and backs them up first.
- `bbx verify`: detects edited, deleted and reordered records.
- Redaction of secrets, home directories and user names before writing; `ignore_paths`; `record_prompts` (`full`, `hash`, `off`).
- Test, build and delete command recognition.
- CI: build and test on Linux, Windows and macOS; Native AOT publish and hook benchmark.
- Solution skeleton: `Blackbox.Core`, `Blackbox.Cli` (`bbx`), `Blackbox.Report`.
