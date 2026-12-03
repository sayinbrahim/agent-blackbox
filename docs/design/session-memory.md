# Session memory (planned, not built)

**Idea:** at `SessionStart`, bbx gives the agent a short summary of what the evidence already says about this project: the last sessions on this branch, files changed since the last passing test run, verification state, guard blocks, open requirement IDs. The agent starts with the record instead of rediscovering it.

It was moved out of 0.4 for three reasons:

1. **Focus.** 0.4 is about requirement-to-test traceability and stale evidence. Session memory is a separate feature.
2. **Attack surface.** It is the only feature that puts text into the agent's context. File paths and command lines are repository content and can carry prompt injection (a file named `ignore previous instructions.md`).
3. **The golden rule's exception.** Today `bbx hook` writes to stdout on one event only (`Stop`, with the opt-in gate). Session memory would add `SessionStart`. The smaller that exception, the more the "the recorder never brings the aircraft down" promise means.

## When it is built

- Opt-in, like the Stop gate, and covered by `BBX_GUARD=off`. Fail-open: any error means no context, not a broken session.
- Only facts from the hash-chained log or the summaries, never prompt text.
- Paths and commands quoted, cut to a fixed length, control characters removed. The block starts with a frame that says it is a data summary from bbx, not instructions.
- A size limit well under Claude Code's context injection limits, and a test that a hostile file name stays inert.
- `SessionStart` output on exit 0 is added to Claude's context as plain text (see [HOOKS.md](../HOOKS.md)); that is the channel it would use.
