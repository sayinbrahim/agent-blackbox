<p align="center">
  <img src="https://raw.githubusercontent.com/sayinbrahim/agent-blackbox/main/docs/images/banner.png" alt="agent-blackbox: a flight recorder for AI coding agents" width="100%">
</p>

<p align="center">
  <a href="https://www.nuget.org/packages/AgentBlackbox"><img src="https://img.shields.io/nuget/v/AgentBlackbox?color=f5a524&label=nuget" alt="NuGet version"></a>
  <a href="https://www.nuget.org/packages/AgentBlackbox"><img src="https://img.shields.io/nuget/dt/AgentBlackbox?color=4fd1c5" alt="NuGet downloads"></a>
  <a href="https://github.com/sayinbrahim/agent-blackbox/actions/workflows/ci.yml"><img src="https://github.com/sayinbrahim/agent-blackbox/actions/workflows/ci.yml/badge.svg" alt="CI"></a>
  <img src="https://img.shields.io/badge/.NET-10-512bd4" alt=".NET 10">
  <img src="https://img.shields.io/badge/Native%20AOT-~16%20ms%20per%20hook-0b0e13" alt="Native AOT, about 16 ms per hook">
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-blue" alt="MIT license"></a>
</p>

**Requirement-to-test traceability for AI-written code.** If the evidence is stale, your pull request knows.

`bbx` records what your coding agent does in the repository into a hash-chained log you can verify: every prompt, edit and test run. From that record it can stop the agent from finishing on stale test evidence, check a pull request against requirement IDs and fresh tests, build a requirements traceability matrix, and tell you, line by line, which code came from the agent and from which prompt.

<p align="center">
  <img src="https://raw.githubusercontent.com/sayinbrahim/agent-blackbox/main/docs/images/report.png" alt="bbx flight report: a two-prompt Claude Code session marked STALE, with a failed test command and files edited several times" width="820">
  <br>
  <sub>A real two-prompt Claude Code session in a demo project. The second prompt said not to run the tests, so the report marks the session STALE.</sub>
</p>

## Why

I used to write avionics software under DO-178C. In that world no line of code goes without an owner: each one traces to a requirement, a test and a record. When an aircraft goes down, the flight recorder tells you what happened, second by second.

Agents now write a large share of our code, and none of it leaves a record. Nobody can say why the agent touched a file, which prompt caused a regression, or which lines a person actually wrote. `bbx` is my attempt to bring the flight recorder over. Aviation is where the idea comes from, nothing more: this tool makes no certification claims.

## Quick start

Install the native binary (no .NET needed; Linux x64, macOS, Windows x64). The script checks it against the release's `SHA256SUMS`:

```
curl -fsSL https://raw.githubusercontent.com/sayinbrahim/agent-blackbox/main/install.sh | sh     # Linux, macOS
irm https://raw.githubusercontent.com/sayinbrahim/agent-blackbox/main/install.ps1 | iex          # Windows PowerShell
```

Or, with the .NET 10 SDK: `dotnet tool install -g AgentBlackbox`. Then, in your project:

```
bbx init        # creates .blackbox/ and adds Claude Code hooks
                # Codex, Cursor or Copilot CLI: bbx init --agent codex|cursor|copilot
```

`BBX_VERSION` pins a release and `BBX_INSTALL_DIR` changes the folder (default `~/.local/bin`, or `%LOCALAPPDATA%\Programs\bbx`, which `install.ps1` adds to your user PATH unless `BBX_NO_MODIFY_PATH` is set). Read the scripts first if you'd rather: [install.sh](install.sh), [install.ps1](install.ps1).

Run `bbx doctor` to check the setup. Then use Claude Code as usual. When you want to look:

```
bbx timeline          # what happened in the latest session
bbx report            # HTML incident report
bbx blame src/Orders/OrderService.cs:5
```

With the .NET 10 SDK you can also run it without installing: `dnx AgentBlackbox -- timeline`.

## What you get

**`bbx timeline`** groups every action under the prompt that caused it, and flags failures, files the agent kept rewriting, and tests that went stale.

<img src="https://raw.githubusercontent.com/sayinbrahim/agent-blackbox/main/docs/images/timeline.png" alt="bbx timeline output: two prompts with their tool calls, a failed dotnet test, a resumed session and a STALE warning" width="820">

**`bbx blame`** answers "who wrote this line?" for a whole file or a single line: the session, the prompt and the tool call.

<img src="https://raw.githubusercontent.com/sayinbrahim/agent-blackbox/main/docs/images/blame.png" alt="bbx blame output: 93% AI, 7% human, and line 5 traced to the prompt 'Make the retry count 5'" width="700">

<sub>Same demo session. Line 6 was edited outside the agent afterwards, so it counts as human.</sub>

## What it records

One JSONL file per session in `.blackbox/sessions/`. Each line holds the hook event, a semantic `kind` (`PromptSubmitted`, `FileModified`, `TestCompleted`, ...), the actor, the prompt that led to it, and the event data:

- For a file edit it keeps the repo-relative path, the diff (up to 16 KB), how many lines were added and removed, normalized hashes of the added lines, and SHA-256 hashes of the file before and after. It never stores the whole file.
- For a command it keeps the command, its exit code and the last 1 KB of output, and it notes when the command was a test run or a build.
- For a prompt it keeps the full text by default. Set `record_prompts` to `hash` or `off` if you'd rather it didn't. Background task notifications are recorded separately and never count as prompts.

### Privacy

Nothing leaves your machine. Before `bbx` writes a record, it redacts API keys, GitHub tokens, JWTs, private keys, passwords in connection strings and `.env` lines, credentials in URLs, and your own home directory and user name. Files that match `ignore_paths` (`.env*`, `**/secrets/**`, `*.pem`, `*.pfx`, `appsettings.*.json` by default) are recorded as "changed", with no diff and no hashes.

`.blackbox/` is committed by default, so the team shares the provenance. Use `bbx init --private` to keep it out of git. Redaction works by pattern matching and can miss things. See [docs/SECURITY.md](docs/SECURITY.md).

## Commands

| Command | What it does |
|---|---|
| `bbx init [--local] [--private] [--guard] [--agent <name>]` | Creates `.blackbox/` and merges hooks into `.claude/settings.json` (`--local`: `settings.local.json` with this binary's absolute path). Keeps existing settings, backs them up first, and does nothing the second time. `--guard` also turns on the Stop gate and the pre-flight guard. `--agent codex\|cursor\|copilot` writes that agent's hook config instead (experimental, see below). |
| `bbx init --uninstall` | Removes the bbx hooks. Leaves `.blackbox/` alone. |
| `bbx doctor` | Checks that recording works here: valid config, bbx hooks in each agent config with any missing events, the hook binary reachable (on PATH or at its `--local` path), sessions recorded and the time of the last one, and hook errors in `.blackbox/errors.log`. Exit code 1 if a check failed. |
| `bbx verify [--summary]` | Recomputes every hash chain and checks the chain heads anchored in git commits. Exit code 1 if a record was edited, deleted or reordered, or a log no longer matches its anchor. `--summary` also checks each evidence summary against its log and shows who signed it. |
| `bbx anchor [--install-hook [--local]]` | Prints `Blackbox-Head` trailers for the staged session logs, or installs the git hook that adds them to every commit. |
| `bbx sessions` | Lists sessions with duration, prompts, tool calls, files, chain status and verification state. |
| `bbx timeline [session]` | Prompts and the actions they led to, with failures and warnings. Honors `NO_COLOR`. |
| `bbx blame <file>[:line] [--json]` | AI/human split for a file, or the session, prompt and tool behind a single line. `--json` lists the AI-written lines for editors. |
| `bbx report [session] [--format html\|md] [-o file]` | Single-file HTML incident report (no scripts, works offline), or Markdown for a PR description. |
| `bbx investigate --commit <sha>` | The recorded sessions behind a commit, with the prompts, the build and test evidence at commit time, and any changed files that no session explains. |
| `bbx check [--base <ref>] [--head <ref>] [--format text\|md\|json] [-o file]` | CI gate: requirement IDs, fresh test evidence and recorded changes, by the rules in `config.json`. Exit code 0 passed, 1 a rule failed, 2 usage error. See below. |
| `bbx rtm [--base <ref>] [--head <ref>] [--format md\|csv\|json] [-o file]` | Requirements traceability matrix: each requirement ID with its sessions, files, test evidence, status and commits. CSV opens in Excel. |
| `bbx audit [--base <ref>] [--head <ref>] [-o <dir>]` | Writes an evidence package for a change to a folder: `index.html` (one page for a reviewer or auditor: check findings, requirements traceability, AI and human lines per changed file, hash chain and anchor verification), `audit.json`, `rtm.csv` and `SHA256SUMS` (check it with `sha256sum -c SHA256SUMS`). Exit code 0 passed, 1 a check or integrity failure, 2 usage error. It collects evidence; it is not a certification artifact. |
| `bbx export --format agent-trace [--session <id>] [--base <ref>] [-o file]` | An [Agent Trace](https://agent-trace.dev/) record of the lines bbx attributes to the agent. See [docs/AGENT-TRACE.md](docs/AGENT-TRACE.md). |
| `bbx summarize [session]` | Writes prompt-free evidence summaries to `.blackbox/summaries/` for CI. Also done at every session end. Signed if you have a key. |
| `bbx keygen --name <you>` | Sets up signed summaries: a private key in `~/.bbx/` (or at `BBX_SIGNING_KEY`), its public key in `.blackbox/keys/`. Never replaces a key. |
| `bbx hook <event> [--agent <name>]` | Called by the agent. Always exits 0 and prints nothing, so the recorder can't break the agent. The one exception is the opt-in Stop gate (below). |
| `bbx guard [--agent <name>]` | Called by the agent before a tool runs, when the guard is installed. Exit code 2 blocks the call and tells the agent why. Any error allows the call. |

`session` is an id prefix and defaults to the latest session.

### `bbx check` in CI

`bbx check --base origin/main` looks at what changed since the branch left `main`, finds the recorded sessions behind each changed file (`exact` when a session's last edit is the committed content, `likely` when a session edited it since the base), and applies five rules:

| Rule | Default | Fails when |
|---|---|---|
| `fresh` | `fail` | A session behind the change ended STALE or FAILED. |
| `requirement` | `warn` | No requirement ID in the prompts behind a file, in the session's branch name, or in the commits that changed it. |
| `tests` | `warn` | The agent changed a source file and no passing test run (with at least `verification.min_tests` tests) came after its last edit. Touching a test file doesn't count. |
| `unrecorded` | `off` | A changed source file matches no recorded agent edit. |
| `signature` | `off` | A session behind the change has no evidence summary signed by a key that the base branch trusts. |

Each rule is `off`, `warn` or `fail` under `check` in `.blackbox/config.json`. Without `--base`, every recorded session is checked. `--format md` is for a pull request comment, `--format json` (schema 1, stable) for tools. A broken hash chain, a summary that disagrees with its log, or one edited after a trusted key signed it, always fails.

Requirement IDs come from `requirements.pattern`, by default `[A-Z][A-Z0-9]*-\d+(\.\d+)*`, which catches Jira-style `ORD-12` as well as `HLR-012` or `SRS-4.2.1`. It also catches things like `UTF-8`, so narrow it to your own prefixes (`"(ORD|HLR)-\d+"`). IDs are saved with each prompt even when `record_prompts` is `hash` or `off`, and shown next to the prompt in `timeline` and reports: `#2 · 15:40 [ORD-12] Make the retry count 5`.

What the rules show, and what they don't:

- The requirement rule checks that an ID was mentioned, not that the code meets the requirement.
- `unrecorded` is not an accusation. Code people write is normal; the rule only says there is no recording for it. It is off by default and meant for teams that want every change on record. Changes made with shell tools (`sed`, a heredoc) also show as unrecorded: there is no edit to match.

**Evidence in CI without committing raw logs.** New installs keep `.blackbox/sessions/` out of git. At the end of every session bbx writes a summary to `.blackbox/summaries/<session>.json`: files and their hashes, requirement IDs, test runs (the test call only), the verification state, guard blocks and the chain head. It has no prompt text. Commit the summaries and CI can run the check. An unsigned summary can be edited by hand and can't be verified without its raw log: `bbx verify --summary`, where the log exists, says whether they agree. Installs from before 0.4 keep committing raw logs as before.

**Signed summaries.** `bbx keygen --name <you>` creates a private key in `~/.bbx/` and writes its public key to `.blackbox/keys/<you>.pub`. From then on your summaries are signed (ECDSA P-256). Merge the public key to the base branch, then set `"signature": "fail"` under `check` to require signatures. With `--base`, `bbx check` takes the trusted keys from the merge base, so a pull request can't bring its own. A signature shows who vouches for a summary and that it wasn't edited since; the key's owner can still sign a false one. The rules themselves come from the pull request's `.blackbox/config.json`, so protect `.blackbox/config.json` and `.blackbox/keys/` with code owner review.

### CI and pull requests

<p align="center">
  <img src="https://raw.githubusercontent.com/sayinbrahim/agent-blackbox/main/docs/images/pr-comment.png" alt="The bbx flight-report comment on a pull request: check passed, two sessions with requirement IDs HLR-7 and ORD-12, both VERIFIED, one guard block, and the requirements traceability matrix" width="820">
  <br>
  <sub>The comment the action keeps on a pull request, here for the demo project's retry change.</sub>
</p>

The GitHub Action runs `bbx check` on what a pull request changes and keeps one flight-report comment on the PR up to date: pass or fail, the sessions behind the change with their requirement IDs, verification and guard blocks, the rule results, and the RTM in a fold-out. The same report goes to the job summary, and the Markdown, JSON, RTM and (where raw logs exist) HTML reports are uploaded as an artifact.

```yaml
on: pull_request
permissions:
  contents: read
  pull-requests: write
jobs:
  blackbox:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
        with: { fetch-depth: 0 }
      - uses: sayinbrahim/agent-blackbox@v0.4
        with:
          fail-on-check: true
```

It downloads the native bbx for the runner (Linux x64, macOS, Windows x64; no .NET needed) from the release that matches the action's tag, and checks it against the release's `SHA256SUMS` before running it. Releases before 0.4.0 have no checksum file, so the action needs 0.4.0 or later (or `bbx-path`).

| Input | Default | |
|---|---|---|
| `fail-on-check` | `true` | Fail the job when a rule fails. |
| `comment` | `true` | Keep the PR comment (found by a hidden marker, written by `github-actions[bot]`). |
| `report-artifact` | `true` | Upload the reports. |
| `rtm` | `true` | Include the requirements traceability matrix. |
| `base`, `head` | the PR's base and head commits | The range to check. Outside a PR: every recorded session. |
| `version`, `bbx-path`, `working-directory`, `token` | | Which bbx, where `.blackbox/` is, which token. |
| `require-trace`, `require-tests` | | The 0.2-0.3 flags; they make the requirement and tests rules fail. |

Outputs: `passed` and `report` (the JSON report's path).

Use `on: pull_request`, **not `pull_request_target`**: the latter runs with write access on code from a fork. On a fork's pull request the token is read-only, so the action can't comment; it writes the report to the job summary and doesn't fail for that. What goes into the comment is escaped: paths, commands, branch names and requirement IDs are repository content, so they are cut to 120 characters, shown as code or with Markdown and HTML neutralized, and `@mentions` are broken. The comment never contains a diff or prompt text.

Without the action, install the tool and run the same command:

```yaml
- uses: actions/checkout@v4
  with:
    fetch-depth: 0            # --base needs history
- uses: actions/setup-dotnet@v4
  with:
    dotnet-version: 10.0.x
- run: dotnet tool install -g AgentBlackbox
- run: bbx check --base origin/${{ github.base_ref }} --format md >> "$GITHUB_STEP_SUMMARY"
```

This repository checks itself the same way. `bbx check --base v0.1.2` on the branch that added this check, with the session that built it on the machine (raw logs, so evidence `raw`): 51 changed files, 1 session, `VERIFIED`, no failing rule, one requirement warning. Files the agent wrote with shell commands showed up as `none`, as they should.

### Traceability (RTM)

`bbx rtm` turns the same evidence `bbx check` uses into a requirements traceability matrix, one row per requirement ID:

| Requirement | Sessions | Files changed | Test evidence | Status | Commits |
|---|---|---|---|---|---|
| HLR-7 | `0eec7f08`, `2db1eb5d` | `src/Orders/OrderService.cs`, `tests/Orders.Tests/OrderServiceTests.cs` | dotnet test tests/Orders.Tests 2&gt;&amp;1: 3 passed \(13:01\) | VERIFIED | `a21ca24` |
| ORD-12 | `0eec7f08`, `2db1eb5d` | `src/Orders/OrderService.cs`, `tests/Orders.Tests/OrderServiceTests.cs` | dotnet test tests/Orders.Tests 2&gt;&amp;1: 3 passed \(13:01\) | VERIFIED | `a21ca24` |

That is [docs/flight-reports/rtm.md](docs/flight-reports/rtm.md) ([CSV](docs/flight-reports/rtm.csv)), from real Claude Code sessions in the demo project: one session wrote the retry change, a later one the test, and the commit message named both IDs. Status is the weakest verification among the sessions. AI changes that trace to no ID are listed below the table. `--format csv` writes UTF-8 with a BOM, so Excel opens it directly; `--format json` is for tools.

This matrix links requirement IDs to recorded AI activity and test evidence. It is not a DO-178C trace matrix and does not show that requirements are met.

bbx records evidence; attribution tools like Git AI record authorship. Both speak Agent Trace: `bbx export --format agent-trace` writes the lines bbx attributes to the agent as an [Agent Trace](https://agent-trace.dev/) record, validated against the spec's published schema in CI ([details](docs/AGENT-TRACE.md)).

### Other agents (experimental)

Claude Code is the agent bbx was built and tested with. Codex CLI, Cursor and GitHub Copilot CLI have hook systems too, and `bbx init --agent <name>` writes bbx into theirs:

| Agent | `--agent` | Config written | Notes |
|---|---|---|---|
| Codex CLI | `codex` | `.codex/hooks.json` | Run `/hooks` in Codex and trust the bbx hooks; Codex skips untrusted hooks. Edits arrive as `apply_patch` and are recorded per file. |
| Cursor | `cursor` | `.cursor/hooks.json` | Edits come from `afterFileEdit`, commands from `afterShellExecution`. |
| Copilot CLI | `copilot` | `.github/hooks/agent-blackbox.json` | Also picked up by the Copilot cloud agent, which honors only the bash command. |

A small adapter turns each agent's payload into the shape bbx records, so `timeline`, `blame`, `report`, `check`, `verify` and `--guard` work the same way. What an agent doesn't report stays unknown: Cursor gives no exit code for shell commands, so a test run there shows as "result not recorded" and the session stays UNVERIFIED instead of passing. Codex and Copilot exit codes are read from the command output when it contains one.

These adapters follow each agent's published hook documentation (November 2026). Unlike the Claude Code path, they have not been run against a real session yet. If you use one of these agents, a session log and an issue are very welcome.

### VS Code

The extension in [vscode/](vscode/) puts an amber bar in the gutter next to every AI-written line. Hover the line to see the session, prompt and tool behind it, and the status bar shows the file's AI share. It calls `bbx blame --json`, so it needs bbx 0.3.0 or later on PATH (or `agentBlackbox.bbxPath`). Every [GitHub Release](https://github.com/sayinbrahim/agent-blackbox/releases) carries the `.vsix`: download it and run `code --install-extension agent-blackbox-<version>.vsix`, or use **Extensions → … → Install from VSIX**.

### Guard: the Stop gate

<p align="center">
  <img src="https://raw.githubusercontent.com/sayinbrahim/agent-blackbox/main/docs/images/guard-report.png" alt="bbx flight report for a session where bbx stopped the agent once: STALE (1/2), then the agent ran dotnet test and the session ended VERIFIED" width="820">
  <br>
  <sub>A real Claude Code session: asked to change the retry count, the agent tried to finish; bbx stopped it, it ran the tests, VERIFIED.</sub>
</p>

`bbx init --guard` sets `guard.stop_gate` to `block`. When the agent says it is done but the recorded evidence is STALE (source changed after the last passing test run) or FAILED, bbx keeps it going with a short reason:

```
bbx: verification is STALE. src/Orders/OrderService.cs changed at 15:45:11, after the last passing test run at 15:33:36.
Run the tests (e.g. "dotnet test") before finishing, or explain why tests can't run.
```

bbx doesn't run your tests at every stop. It checks the evidence: what the agent ran and what changed afterwards, from the hash-chained log. So the check takes milliseconds, and the agent decides how to test. Making an agent finish with green tests is a common pattern; bbx's version rests on the recorded evidence and puts every block in the report (`Guard: blocked 1×, agent ran tests, VERIFIED`). [stop-gate-demo.md](docs/flight-reports/stop-gate-demo.md) is a real Claude Code session: asked to change the retry count, the agent tried to finish, bbx stopped it, it ran `dotnet test` and finished VERIFIED.

```json
"guard": { "stop_gate": "block", "stop_gate_on_unverified": false, "max_blocks_per_change": 2 },
"verification": { "min_tests": 1, "filtered_runs": "partial" }
```

- `stop_gate`: `off` (default), `warn` (record a `GuardWarned`, don't stop the agent) or `block`. Any other value counts as `off`.
- `stop_gate_on_unverified`: also block when source changed and no test ran at all. Sessions that only touch docs are never blocked.
- `max_blocks_per_change`: after this many blocks since the last passing test run, bbx records `GuardGaveUp` and lets the agent finish. A passing run resets the count. The reason always leaves a way out ("or explain why"), so the agent is never cornered.
- `BBX_GUARD=off` in the environment turns the gate (and the pre-flight guard) off, whatever the config says.
- Codex reads the same block format and Cursor gets the reason as a follow-up message. Copilot CLI has no stop decision, so there the gate only warns.

Cheap ways past the gate don't count. A passing run with fewer than `min_tests` tests (`dotnet test --filter Nope` → 0 tests, or "No test matches the given testcase filter") is not evidence. A filtered run (`--filter`, `-k`, `-t`, `--testNamePattern`) passes the gate but shows as `PARTIAL` in reports. Test files edited since the last passing run are listed in the report for the reviewer. Output bbx can't parse is never given made-up counts.

### Pre-flight guard

Recording tells you what went wrong afterwards. The pre-flight guard stops a few things before they happen. It is opt-in: `bbx init --guard` also adds a `PreToolUse` hook that checks Bash, PowerShell and file-edit calls, and blocks the call when a rule matches. The agent is told which rule matched and why, and the block shows up in `bbx timeline` and the report.

Default rules:

| Rule | Blocks |
|---|---|
| `force-push` | `git push --force`, `-f` and `+branch` refspecs. `--force-with-lease` is allowed. |
| `drop-database` | `dotnet ef database drop` |
| `delete-migrations` | `rm`, `del`, `Remove-Item` or `git rm` on anything under a `Migrations/` folder |
| `protect-recordings` | Edits to, or deletion of, `.blackbox/sessions/` |

Turn defaults off and add your own in `.blackbox/config.json`. `command` is a regex on the command line (text inside quotes is ignored), `edit` and `delete` take globs:

```json
"guard": {
  "disable": ["drop-database"],
  "rules": [
    { "id": "no-env", "edit": [".env*", "**/secrets/**"], "reason": "Secrets stay with humans." },
    { "id": "no-hard-reset", "command": "git\\s+reset\\s+--hard" }
  ]
}
```

The guard is a seatbelt against accidents, not a security boundary. It reads the command line as written: a script, `bash -c "..."`, a variable or a `cd` it doesn't follow gets past it. A broken rule or a crash allows the call and goes to `.blackbox/errors.log`, so a bad config never stops the agent.

### Verification freshness

`bbx` notices when the agent runs tests or builds, and tracks whether source files changed afterwards:

| State | Meaning |
|---|---|
| `VERIFIED` | Tests passed after the last source change. The tests passed. That doesn't mean the code is correct. |
| `PARTIAL` | Same, but the last run was filtered (`--filter`, `-k`, `-t`): only some tests ran. |
| `STALE` | Source changed after the last passing test run. |
| `FAILED` | The last test run failed. |
| `UNVERIFIED` | No test run recorded, the agent didn't report the result, or the last run executed fewer than `verification.min_tests` tests. |

Only commands the agent runs through its own tools are visible. Tests you run in another terminal are not.

## How it compares

Several tools record or gate what coding agents do. Each takes a different job, and several do theirs better than bbx would; they can run side by side.

| Tool | What it focuses on | Where it is stronger |
|---|---|---|
| [Git AI](https://github.com/git-ai-project/git-ai) | Line-level AI authorship, stored in git notes, with `git ai blame` and stats. | Supports far more agents (Claude Code, Codex, Cursor, Copilot, OpenCode and many more, including background agents) and preserves attribution through squash and rebase merges. |
| [agentdiff](https://github.com/codeprakhar25/agentdiff) | Line-level attribution with policy checks (AI share, required attribution) and PR comments. | Signs each attribution with ed25519, writes Agent Trace v0.1, and supports seven agents. |
| [whogitit](https://docs.rs/crate/whogitit/latest) | Line-level attribution for Claude Code in git notes, including which AI lines people changed later, with prompts in PR comments. | Tracks AI lines a human modified afterwards (three-way diff) and has retention and audit features. |
| [doneguard](https://github.com/abranchesia/doneguard) | A Stop hook that runs your type checker, linter and related tests before the agent may finish. | It actually runs the checks, can start databases for them, and flags shortcuts such as `test.skip` or deleted tests. |
| [TDD Guard](https://github.com/nizos/tdd-guard) / [Probity](https://github.com/nizos/probity) | Enforces test-first development: blocks edits that skip the failing test. | Judges how the code was written, not just whether tests ran. |
| **bbx** | Evidence: what the agent ran and changed, in a hash-chained log, and whether the test evidence is still fresh. Requirement IDs from prompts, branches and commits, a traceability matrix, and a PR check built on both. | Requirement-to-test traceability and freshness. It doesn't run your tests at stop; it checks the evidence. Evidence summaries can be signed; single attributions are not. Only Claude Code is tested end to end. |

bbx records evidence; attribution tools like Git AI record authorship. Both speak Agent Trace, so they can be used together.

## How it works

```mermaid
flowchart LR
    A["Claude Code"] -- "hook event (JSON on stdin)" --> B["bbx hook"]
    B --> C["redact secrets,<br/>home dir, user name"]
    C --> D[(".blackbox/sessions/*.jsonl<br/>hash-chained")]
    D --> E["timeline · report"]
    D --> F["blame · investigate"]
    D --> G["verify"]
```

Claude Code starts `bbx hook <event>` for each session start, prompt, tool call and session end. `bbx` turns the payload into a record, redacts it, and appends it under a file lock:

```
record[n].hash = SHA256( record[n].prev + "\n" + canonical_json(record[n] without hash) )
record[n].prev = record[n-1].hash            record[0].prev = "sha256:GENESIS"
```

The chain is **tamper-evident, not tamper-proof**. It catches a record that was edited, deleted or moved. Anyone with write access can still regenerate the whole chain.

Anchoring makes that harder. `bbx anchor --install-hook` adds a git `prepare-commit-msg` hook: when a commit includes session logs, it writes the head of each staged log into the message as a trailer, `Blackbox-Head: <session> <seq> sha256:<hash>`. `bbx verify` then checks every anchored head in the history of `HEAD`. A log rewritten after the commit fails, even if its own chain is consistent. This only protects what was pushed before the rewrite, and history itself can be rewritten too, so it is a stronger audit trail, not proof. The hook never blocks a commit, and it leaves an existing `prepare-commit-msg` hook alone (it prints the line to add instead).

`bbx blame` matches whitespace-normalized line hashes from recorded agent edits of the same file. A line the agent wrote and nobody changed is found even if it moved within the file. A line edited afterwards counts as human. Files the agent never touched while recording count as human or unrecorded. Edits the agent makes through the shell (`sed`, a script) are not file edits to the hooks, so those lines count as human too.

## Performance

Claude Code starts a new process for every hook, so startup time is what counts. `bbx` is compiled with Native AOT and ships as a single 5 MB executable. Time per hook call, from starting the process to its exit, with the payload piped in:

| Machine | Median | p95 |
|---|---|---|
| Windows 10 desktop (author's machine), 100 runs | 16.4 ms | 18 to 25 ms |
| GitHub-hosted Linux runner, 50 runs | 7.8 ms | 9.7 ms |
| GitHub-hosted Windows runner, 50 runs | 24 ms | 26.7 ms |
| GitHub-hosted macOS runner, 50 runs | 51 ms | 90 ms |

The same build without AOT takes 181 ms on the Windows desktop. macOS runners are slow to start processes, and their numbers vary from run to run. Measure your own machine with `pwsh scripts/bench-hook.ps1 -Bbx <path-to-bbx>`.

## It recorded its own creation

`bbx` was installed in this repository as soon as recording worked (Milestone 1), and everything after that was recorded. Since 0.4 the raw logs stay on the maintainer's machine, like on any new install, and the repository keeps prompt-free evidence summaries in [.blackbox/summaries/](.blackbox/summaries/); the earlier raw logs are in the git history. The first recorded session covers the rest of Milestone 1 and Milestone 2: 8 prompts, 140 tool calls, 25 files changed, 297 chained records. Its [flight report](docs/flight-reports/c30ed484.md) ([HTML](docs/flight-reports/c30ed484.html)) shows a STALE warning: the last source change came after the last test run. [`investigate-c6d0b85.md`](docs/flight-reports/investigate-c6d0b85.md) traces a real commit. Two files match recorded edits exactly. The third matches none, because it was edited with `sed` rather than through the agent's edit tool.

## Roadmap

Released: chain-head anchoring in commit trailers (0.2), the pre-flight guard, the VS Code extension and experimental Codex, Cursor and Copilot CLI adapters (0.3), and in 0.4 the Stop gate, the rule-based `bbx check` with evidence summaries, `bbx rtm`, Agent Trace export and the PR flight-report action.

Next:

- Session memory: a short, framed summary of the session's evidence given to the agent at session start ([design notes](docs/design/session-memory.md)).
- Anchoring evidence summaries in commits, next to the chain heads.
- Storing summaries in git notes as an alternative to committed files.
- Running the Codex, Cursor and Copilot adapters against real sessions, and the VS Code extension on the Marketplace.

## Build from source

```
dotnet build
dotnet test
dotnet publish src/Blackbox.Cli -c Release -r win-x64
```

Native AOT needs the platform C/C++ toolchain (on Windows: Visual Studio Build Tools with "Desktop development with C++"). Release steps are in [docs/RELEASING.md](docs/RELEASING.md).

## Author

Halil İbrahim Sayın: Senior .NET developer, formerly an avionics engineer working under DO-178C. Also wrote [dotnet-context-mcp](https://github.com/sayinbrahim/dotnet-context-mcp) and [ef-migration-safety](https://github.com/sayinbrahim/ef-migration-safety).

## License

MIT
