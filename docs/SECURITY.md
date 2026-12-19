# Security

## What agent-blackbox does and does not promise

- The hash chain is **tamper-evident, not tamper-proof**. It detects edits, deletions and reordering inside a session log. It cannot stop someone from rewriting the entire chain from scratch. With `bbx anchor --install-hook`, each commit that includes session logs carries their chain heads as `Blackbox-Head` trailers, and `bbx verify` fails when a log no longer matches a commit that anchored it. That covers logs rewritten after a commit was shared. It does not cover rewritten git history, or logs that were never committed.
- A recorded session does not mean every action was captured. Only what the agent passes to hooks is visible. The Codex, Cursor and Copilot adapters are experimental and built from those agents' docs; each sees less than the Claude Code hooks (Cursor reports no shell exit codes, for example). Commands run in a separate terminal are not seen.
- The pre-flight guard (`bbx init --guard`) is a seatbelt, not a security boundary. It matches the command line as written, so scripts, `bash -c`, variables and `cd` can get around it, and any error in the guard allows the call. It stops accidents, not an agent that is trying to get past it.
- Evidence summaries (`.blackbox/summaries/`) have no prompt text, but they are plain JSON: anyone can edit an unsigned one, and without its raw log nobody can tell. `bbx verify --summary` compares a summary with its log where the log exists.
- Signed summaries (`bbx keygen`, ECDSA P-256) show which key vouches for a summary and that it was not edited since. They do not show that it is true: the key's owner can sign a false summary, and so can any program running as that user, the coding agent included, because the private key is an unencrypted file in `~/.bbx/`. `bbx check --base` trusts only public keys that are already in the merge base. The rules are read from the checked-out `.blackbox/config.json`, so a pull request can turn one off; require code owner review for `.blackbox/config.json` and `.blackbox/keys/`. Removing a public key from the base branch stops it being trusted for later checks; there is no other revocation.
- Nothing is sent over the network. All data stays in `.blackbox/` in your repository.

## Secrets

Redaction runs on every string in a record before it is written to disk: tokens, keys, passwords, connection strings, private keys, URL credentials, `.env` lines, and the current user's home directory and user name (other `C:\Users\<name>`, `/home/<name>` and `/Users/<name>` paths become `~`). Claude Code's `transcript_path` and `scratchpad_dir` are dropped. Paths matching `ignore_paths` are recorded as "file changed" without a diff. Redaction is pattern-based and can miss things; review `.blackbox/` before committing it if you work with sensitive data, or use `bbx init --private`.

## Reporting a vulnerability

Open a private security advisory on GitHub.
