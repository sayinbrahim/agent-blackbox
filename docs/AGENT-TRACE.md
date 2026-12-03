# Agent Trace export

`bbx export --format agent-trace` writes one [Agent Trace](https://agent-trace.dev/) record: the lines bbx attributes to recorded agent edits, grouped by file and session.

Checked against the spec on 2026-12-03: **Agent Trace 0.1.0, status RFC, dated January 2026**, released under CC BY 4.0. The record is validated against the published schema, <https://agent-trace.dev/schemas/v1/trace-record.json> (JSON Schema draft 2020-12), in CI (the `vscode` job fetches it and runs `ajv`). The schema file states no license, so it is fetched at CI time and not copied into this repository. The spec's GitHub repository (`cursor/agent-trace`) returned 404 on that date.

## What bbx writes

| Field | Value |
|---|---|
| `version` | `"0.1"`. The spec's examples say `"0.1.0"`, but the published schema only accepts `major.minor` (`^[0-9]+\.[0-9]+$`), so bbx writes what validates. |
| `id`, `timestamp` | A new UUID and the export time. |
| `vcs` | `git` and the commit of `--head` (default `HEAD`). Left out when there is no commit. |
| `tool` | `agent-blackbox` and its version. |
| `files[].conversations[]` | One per session that wrote lines in the file. `contributor.type` is `ai`; `model_id` is set when the session recorded a model and its provider is known (`anthropic/…`, `openai/…`, `google/…`), and left out otherwise. `related` holds `{"type": "session", "url": "urn:agent-blackbox:session:<id>"}`. |
| `ranges` | Contiguous lines that `bbx blame` attributes to that session, in the working tree. Trivial lines (braces, blanks) between or after them join the range; a line someone else wrote ends it. |
| `metadata["dev.agent-blackbox"]` | Per session: `id`, `verification` (VERIFIED, PARTIAL, STALE, FAILED, UNVERIFIED) and `requirement_ids`. |

Not written: prompt text, diffs, commands, `content_hash` (bbx hashes lines with its own normalization, which is not the spec's position-independent hash).

## Limits

- The schema requires line ranges, so there is no file-level fallback. A file whose lines bbx can't attribute (edited by shell commands, or changed since) has no conversation for those lines.
- Ranges describe the working tree at export time. Export from a clean checkout of the commit you name, or the lines may not match `vcs.revision`.
- Options: `--session <id>` exports one session's lines; `--base <ref>` limits the files to those changed since the merge base.

bbx records evidence; attribution tools like Git AI record authorship. Both speak Agent Trace.
