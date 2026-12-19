# agent-blackbox (`bbx`)

**Requirement-to-test traceability for AI-written code.** If the evidence is stale, your pull request knows.

`bbx` records what your coding agent does in the repository into a hash-chained log you can verify: every prompt, edit and test run. From that record it can stop the agent from finishing on stale test evidence, check a pull request against requirement IDs and fresh tests, build a requirements traceability matrix, and tell you, line by line, which code came from the agent and from which prompt.

![bbx flight report: the agent tried to finish on stale evidence, bbx stopped it, it ran the tests and the session ended VERIFIED](https://raw.githubusercontent.com/sayinbrahim/agent-blackbox/main/docs/images/guard-report.png)

## Quick start

```
dotnet tool install -g AgentBlackbox
bbx init            # in your project: .blackbox/ and Claude Code hooks
bbx init --guard    # also stop the agent from finishing on stale test evidence
```

Then use your agent as usual, and look:

```
bbx timeline                          # what happened in the latest session
bbx report                            # HTML incident report
bbx blame src/Orders/OrderService.cs:5
bbx check --base origin/main          # CI gate: requirement IDs, fresh tests
bbx rtm --base origin/main            # requirements traceability matrix
```

Codex CLI, Cursor and Copilot CLI are supported experimentally (`bbx init --agent codex|cursor|copilot`).

## Commands

| Command | What it does |
|---|---|
| `bbx init [--guard] [--agent <name>]` | Creates `.blackbox/` and merges hooks into the agent's settings (backs them up first). |
| `bbx timeline`, `bbx sessions` | Prompts and the actions they led to; the list of sessions. |
| `bbx blame <file>[:line] [--json]` | Which lines the agent wrote, from which session and prompt. |
| `bbx report [--format html\|md]` | Single-file incident report for a session. |
| `bbx check [--base <ref>] [--format text\|md\|json]` | CI gate: fresh test evidence, requirement IDs, recorded changes. Exit 1 on a failed rule. |
| `bbx rtm [--format md\|csv\|json]` | Requirements traceability matrix; CSV opens in Excel. |
| `bbx export --format agent-trace` | An Agent Trace record of the lines bbx attributes to the agent. |
| `bbx verify [--summary]` | Recomputes the hash chains and checks anchored chain heads. |
| `bbx summarize` | Prompt-free evidence summaries for CI. |
| `bbx keygen --name <you>` | Sets up signed evidence summaries. |
| `bbx investigate --commit <sha>` | The sessions behind a commit, with the test evidence at commit time. |

The hash chain is tamper-evident, not tamper-proof. The requirement rule checks that an ID was mentioned, not that the code meets the requirement.

Full documentation, the GitHub Action and the VS Code extension: <https://github.com/sayinbrahim/agent-blackbox>
