# Architecture

```
Claude Code hook --stdin JSON--> bbx hook <event> --append + hash chain--> .blackbox/sessions/<session>.jsonl
                                                                                  |
                                        bbx verify | sessions | timeline | report | blame | investigate
```

## Projects

| Project | Responsibility |
|---|---|
| `Blackbox.Core` | Record model, canonical JSON, hash chain, storage and file lock, redaction, provenance. No external dependencies. |
| `Blackbox.Cli` | The `bbx` executable. Native AOT. |
| `Blackbox.Report` | HTML and Markdown report generation. Templates are embedded resources. |

## The golden rule

The recorder never brings the aircraft down. The guard is opt-in, fail-open, and only speaks on Stop.

`bbx hook` always exits 0. Its stdout is empty for every event, with one exception: with the Stop gate on (`guard.stop_gate` is `block`), a `Stop` whose recorded evidence is STALE or FAILED prints one JSON line, `{"decision":"block","reason":"..."}`. The event is recorded first; the gate decides afterwards in its own task. Any exception, an unreadable config or log, or a blown 2 second budget means empty stdout, and the error goes to `.blackbox/errors.log`. `BBX_GUARD=off` turns the gate off whatever the config says.

The gate does not run tests. It reads the evidence from `.blackbox/state/<session>.json`, a cache of the verification state that each append updates inside the store lock while the gate is on (with the gate off, nothing is written, so the hot path is unchanged). The cache is not evidence and is outside the chain: when it is missing, unreadable, or does not end at the log's last record (`seq` and `hash`), it is rebuilt from the log. A loop counter per change period (GuardBlocked records since the last passing test run) lets the agent through after `max_blocks_per_change` blocks.

The opt-in guard (`bbx guard`) is the only command that can stop a tool call: exit code 2 with the reason on stderr. It is a separate hook, so the recorder's behaviour does not change. It fails open: bad input, a bad rule, or a check slower than 2 seconds allows the call. A block is recorded as a `ToolBlocked` record (event `GuardBlocked`).

## Other agents

`AgentAdapter` turns Codex, Cursor and Copilot CLI hook payloads into Claude Code-shaped payloads before `RecordBuilder` sees them, so records, the chain, provenance and the guard have one code path. One payload can become several (a Codex `apply_patch` over three files gives three edit records). Fields an agent doesn't send are not invented: a shell command without an exit code gets `success: null` and is not counted as a passing test. `SessionStarted` records carry `data.agent`, and file edits keep the agent's own tool name in `data.agent_tool`.

## Record format

One JSON object per line, written in canonical form. Fields: `v`, `seq`, `ts`, `session`, `event` (raw hook name), `kind` (semantic type, omitted for `PreToolUse` and tools without one), `actor` (`agent`, `human`, `system`), `tool`, `prompt_seq`, `data`, `raw_extra` (unknown payload fields, for forward compatibility), `prev`, `hash`.

`PromptSubmitted` carries `requirement_ids` (0.4+) when the prompt names any, also when `record_prompts` is `hash` or `off`. Commands count as test, build or delete runs only where a simple command starts with them: quoted text, heredoc bodies and arguments (`echo dotnet test`) don't, so test evidence can't be faked by mentioning a test command.

Evidence summaries (`.blackbox/summaries/<session>.json`, schema 1) are written at `SessionEnd` and by `bbx summarize`. They hold no prompt text and no full shell lines: files with `before_hash`/`after_hash`/edit count/last edit/requirement IDs, test calls with time, result and counts, the verification state, guard counts, and `chain` (`records`, `head`). `bbx check` reads them where raw logs are absent and checks committed ones against raw logs where both exist (the summary's head must be the log's record at that position). With a signing key, `signature` holds `alg` (`ES256`), `key` (SHA-256 of the public key) and `value` over the canonical JSON of everything else.

Record kinds written by bbx itself, not by a hook payload: `ToolBlocked` (event `GuardBlocked`, the pre-flight guard stopped a tool call), and `GuardBlocked`, `GuardWarned` and `GuardGaveUp` (event `StopGate`, actor `system`; data `state`, `reason`, `max_blocks`, plus `block_no` or `blocks`). They don't move `prompt_seq`, aren't prompts or file changes, and don't change freshness; a passing test run resets the gate's counter.

`prompt_seq` points to the latest user prompt. Background task notifications (Claude Code sends them as `UserPromptSubmit` wrapped in `<task-notification>`) are recorded as `TaskNotification` and keep the current `prompt_seq`; a `SessionStart` inside a session (resume, compact, clear) has none. Readers derive attribution from record order with the same rules, so logs written before 0.1.2, where notifications moved `prompt_seq`, read correctly without touching the chain. Reports number prompts 1, 2, 3 in session order; `seq` stays the record's position in the chain.

Each record carries `prev` (hash of the previous record, `sha256:GENESIS` for the first) and `hash = SHA256(prev + "\n" + canonical_json(record without hash))`. Canonical JSON: keys sorted ordinally, no whitespace, UTF-8, numbers as written. Appends take `.blackbox/.lock` (exclusive open with retry) and read `seq`/`prev` from the last line inside the lock.

The chain is tamper-evident, not tamper-proof: anyone with write access can rewrite the whole chain. Anchors narrow that: a `prepare-commit-msg` hook (`bbx anchor --install-hook`) adds `Blackbox-Head: <session> <seq> sha256:<hash>` for the head of each session log staged in the commit (the staged blob, not the working tree, since the agent keeps appending). `bbx verify` reads those trailers from `git log HEAD` and requires each anchored record to still exist with the same hash.

## Read side

`SessionLog` loads a session file and verifies its chain. `SessionAnalysis` derives everything the readers show from the records alone: prompt groups, file touches, anomalies and verification freshness. `Provenance.Blame` and `Investigator` add the current working tree and git (`git` is only invoked by `investigate`, never by the hook). `Blackbox.Report` renders the HTML (embedded template, inline CSS, no scripts) and Markdown reports.

Everything in a report is deterministic evidence from the log. Nothing is inferred by a model.
