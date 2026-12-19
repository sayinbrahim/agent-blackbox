using System.CommandLine;
using System.Reflection;
using System.Text;
using Blackbox.Core;

namespace Blackbox.Cli;

public static class Program
{
    public static string Version { get; } =
        typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    public static int Main(string[] args)
    {
        // Hot path: hooks run on every tool call, so skip command-line parsing entirely.
        if (args.Length > 0 && args[0] == "hook")
        {
            using var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
            return RunHook(args.Length > 1 ? args[1] : "", stdin, Environment.GetEnvironmentVariable("CLAUDE_PROJECT_DIR"), AgentArg(args), Stdout);
        }
        if (args.Length > 0 && args[0] == "guard")
        {
            using var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
            return RunGuard(stdin, Console.Error, Environment.GetEnvironmentVariable("CLAUDE_PROJECT_DIR"), AgentArg(args), Console.Out);
        }
        Console.OutputEncoding = new UTF8Encoding(false);
        return BuildCommand().Parse(args).Invoke();
    }

    /// <summary>Raw stdout, opened only when the Stop gate has something to say: touching Console.Out costs milliseconds on Linux.</summary>
    private static TextWriter Stdout() => new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };

    private static string AgentArg(string[] args)
    {
        var i = Array.IndexOf(args, "--agent");
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : AgentAdapter.ClaudeCode;
    }

    /// <summary>bbx check exit codes: 0 passed, 1 a rule failed, 2 a usage error (no .blackbox, bad ref, bad pattern).</summary>
    private static int CheckExit(Func<int> run)
    {
        try
        {
            return run();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
    }

    /// <summary>Runs a read command, turning expected failures (no .blackbox, unknown session, git errors) into a message and exit code 1.</summary>
    private static int Guard(Func<int> run)
    {
        try
        {
            return run();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    /// <summary>BBX_GUARD=off turns off the Stop gate and the pre-flight guard, whatever config.json says.</summary>
    public static bool GuardKilled() => string.Equals(Environment.GetEnvironmentVariable("BBX_GUARD"), "off", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The recorder never brings the aircraft down: always exit 0. Stdout stays empty, except for one case: on Stop, with the
    /// opt-in Stop gate, a single JSON line that tells the agent to run the tests. Recording comes first; the gate decides after it,
    /// in its own task, and any error or a blown 2 s budget means silence.
    /// </summary>
    public static int RunHook(string eventName, TextReader stdin, string? projectDir, string agent = AgentAdapter.ClaudeCode, Func<TextWriter>? stdout = null)
    {
        var now = DateTimeOffset.UtcNow;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var budget = TimeSpan.FromSeconds(2); // hard ceiling; a slow disk must not stall the agent
        try
        {
            string? root = null;
            var appended = new List<System.Text.Json.Nodes.JsonObject>();
            var work = Task.Run(() =>
            {
                try
                {
                    root = HookRecorder.Record(eventName, stdin.ReadToEnd(), projectDir, Version, now, agent, appended);
                }
                catch (Exception ex)
                {
                    var r = (ex as RecorderException)?.Root ?? HookRecorder.FindRoot(projectDir) ?? HookRecorder.FindRoot(Environment.CurrentDirectory);
                    if (r is not null)
                    {
                        HookRecorder.LogError(r, ex.InnerException ?? ex, now);
                    }
                }
            });
            if (!work.Wait(budget) || stdout is null || root is null || GuardKilled()
                || appended.LastOrDefault() is not { } stop || stop.Kind() != "AgentStopped")
            {
                return 0;
            }
            var remaining = budget - clock.Elapsed;
            var gate = Task.Run(() =>
            {
                try
                {
                    var config = BlackboxConfig.Load(Path.Combine(root, HookRecorder.DirName, "config.json"));
                    return StopGate.Run(root, stop.S("session") ?? "", config, Version, now, canBlock: agent != "copilot");
                }
                catch (Exception ex)
                {
                    HookRecorder.LogError(root, ex, now);
                    return null;
                }
            });
            if (remaining > TimeSpan.Zero && gate.Wait(remaining) && gate.Result is { Action: GateAction.Block, Reason: { } reason })
            {
                // Claude Code and Codex read {"decision":"block","reason":...}; Cursor's stop hook takes a follow-up message.
                var json = agent == "cursor"
                    ? new System.Text.Json.Nodes.JsonObject { ["followup_message"] = reason }
                    : new System.Text.Json.Nodes.JsonObject { ["decision"] = "block", ["reason"] = reason };
                stdout().WriteLine(json.ToJsonString());
            }
        }
        catch
        {
            // Swallow everything, including failures while logging.
        }
        return 0;
    }

    /// <summary>
    /// Pre-flight check for a PreToolUse event: exit 2 with the reason on stderr blocks the tool call.
    /// Anything that goes wrong (bad input, bad config, slow disk) allows the call: a broken guard must not stop the agent.
    /// </summary>
    public static int RunGuard(TextReader stdin, TextWriter stderr, string? projectDir, string agent = AgentAdapter.ClaudeCode, TextWriter? stdout = null)
    {
        var message = Check(stdin, projectDir, agent);
        try
        {
            if (message is not null)
            {
                stderr.WriteLine(message);
            }
            // Cursor reads the decision from stdout and blocks on missing JSON; Copilot takes the reason from it.
            var decision = agent switch
            {
                "cursor" => message is null
                    ? new System.Text.Json.Nodes.JsonObject { ["permission"] = "allow" }
                    : new System.Text.Json.Nodes.JsonObject { ["permission"] = "deny", ["user_message"] = message, ["agent_message"] = message },
                "copilot" when message is not null => new System.Text.Json.Nodes.JsonObject { ["permissionDecision"] = "deny", ["permissionDecisionReason"] = message },
                _ => null,
            };
            if (decision is not null)
            {
                stdout?.WriteLine(decision.ToJsonString());
            }
        }
        catch
        {
            // a closed pipe must not turn into a crash
        }
        return message is null ? 0 : 2;
    }

    /// <returns>The block message, or null to allow the call.</returns>
    private static string? Check(TextReader stdin, string? projectDir, string agent)
    {
        if (GuardKilled())
        {
            return null;
        }
        var now = DateTimeOffset.UtcNow;
        string? root = null;
        try
        {
            var json = stdin.ReadToEnd();
            var check = Task.Run(() =>
            {
                try
                {
                    return Blackbox.Core.Guard.Check(json, projectDir, agent);
                }
                catch (Exception ex)
                {
                    root = HookRecorder.FindRoot(projectDir) ?? HookRecorder.FindRoot(Environment.CurrentDirectory);
                    if (root is not null)
                    {
                        HookRecorder.LogError(root, ex, now);
                    }
                    return null;
                }
            });
            if (!check.Wait(TimeSpan.FromSeconds(2)) || check.Result is not { } outcome)
            {
                return null;
            }
            var record = Task.Run(() =>
            {
                try
                {
                    Blackbox.Core.Guard.Record(outcome, Version, now);
                }
                catch (Exception ex)
                {
                    HookRecorder.LogError(outcome.Root, ex, now);
                }
            });
            record.Wait(TimeSpan.FromSeconds(1)); // the block stands even if recording it fails
            return Blackbox.Core.Guard.Message(outcome.Block);
        }
        catch
        {
            return null;
        }
    }

    private static RootCommand BuildCommand()
    {
        var root = new RootCommand("bbx - a flight recorder for AI coding agents.");

        var uninstall = new Option<bool>("--uninstall") { Description = "Remove bbx hooks from every agent config bbx writes (.claude/, .codex/, .cursor/, .github/hooks/)." };
        var local = new Option<bool>("--local") { Description = "Write hooks to .claude/settings.local.json with the absolute path of this bbx binary." };
        var @private = new Option<bool>("--private") { Description = "Add .blackbox/ to .gitignore so recordings stay on this machine." };
        var guard = new Option<bool>("--guard") { Description = "Also install the pre-flight guard: a PreToolUse hook that blocks force pushes, deleted migrations and the rules in config.json." };
        var agent = new Option<string>("--agent") { Description = "The agent to record: claude-code (default), or codex, cursor, copilot (experimental).", DefaultValueFactory = _ => AgentAdapter.ClaudeCode };
        var init = new Command("init", "Set up .blackbox/ and install the agent's hooks in this project.") { uninstall, local, @private, guard, agent };
        init.SetAction(r => Guard(() =>
        {
            var dir = Environment.CurrentDirectory;
            var messages = r.GetValue(uninstall)
                ? Installer.Uninstall(dir)
                : Installer.Install(dir, r.GetValue(local), r.GetValue(@private), Environment.ProcessPath, r.GetValue(guard), r.GetValue(agent)!);
            foreach (var m in messages)
            {
                Console.WriteLine(m);
            }
            return 0;
        }));
        root.Subcommands.Add(init);

        var verifySummary = new Option<bool>("--summary") { Description = "Also check that each evidence summary matches its session log, and who signed it." };
        var verify = new Command("verify", "Recompute the hash chain of every session and check the chain heads anchored in git commits. Exit code 1 on any mismatch.") { verifySummary };
        verify.SetAction(r => Verify(Environment.CurrentDirectory, r.GetValue(verifySummary)));
        root.Subcommands.Add(verify);

        var messageFile = new Option<string?>("--message-file") { Description = "Add Blackbox-Head trailers to this commit message file (used by the git hook). Always exits 0." };
        var installHook = new Option<bool>("--install-hook") { Description = "Install a git prepare-commit-msg hook that anchors staged session logs in every commit." };
        var anchorLocal = new Option<bool>("--local") { Description = "With --install-hook: call this bbx binary by absolute path instead of 'bbx' on PATH." };
        var anchor = new Command("anchor", "Print Blackbox-Head trailers for the session logs staged for the next commit.") { messageFile, installHook, anchorLocal };
        anchor.SetAction(r => Anchor(Environment.CurrentDirectory, r.GetValue(messageFile), r.GetValue(installHook), r.GetValue(anchorLocal)));
        root.Subcommands.Add(anchor);

        var doctor = new Command("doctor", "Check that recording works here: hooks installed, bbx reachable, sessions recorded, hook errors. Exit code 1 if a check failed.");
        doctor.SetAction(_ => Guard(() => Doctor.Run(Environment.CurrentDirectory, Console.Out)));
        root.Subcommands.Add(doctor);

        var sessions = new Command("sessions", "List recorded sessions.");
        sessions.SetAction(_ => Guard(() => Readers.Sessions(Environment.CurrentDirectory, Console.Out, Ansi.Auto())));
        root.Subcommands.Add(sessions);

        Argument<string?> SessionArg() => new("session") { Description = "Session id or prefix. Default: latest.", Arity = ArgumentArity.ZeroOrOne };

        var timelineSession = SessionArg();
        var timeline = new Command("timeline", "Show a session as prompts and the actions they led to. Honors NO_COLOR.") { timelineSession };
        timeline.SetAction(r => Guard(() => Readers.Timeline(Environment.CurrentDirectory, r.GetValue(timelineSession), Console.Out, Ansi.Auto())));
        root.Subcommands.Add(timeline);

        var blameTarget = new Argument<string>("file") { Description = "File, optionally with :line (e.g. src/Orders/OrderService.cs:57)." };
        var blameJson = new Option<bool>("--json") { Description = "Print the AI-written lines of the file as JSON (for editors)." };
        var blame = new Command("blame", "Show which lines were written by the agent, in which session and from which prompt.") { blameTarget, blameJson };
        blame.SetAction(r => Guard(() => r.GetValue(blameJson)
            ? Readers.BlameJson(Environment.CurrentDirectory, r.GetValue(blameTarget)!, Console.Out)
            : Readers.Blame(Environment.CurrentDirectory, r.GetValue(blameTarget)!, Console.Out, Ansi.Auto())));
        root.Subcommands.Add(blame);

        var reportSession = SessionArg();
        var format = new Option<string>("--format") { Description = "html (default) or md.", DefaultValueFactory = _ => "html" };
        var output = new Option<string?>("--output", "-o") { Description = "Output file. Default: bbx-report-<session>.html, or stdout for md." };
        var report = new Command("report", "Write an incident report for a session.") { reportSession, format, output };
        report.SetAction(r => Guard(() => Readers.Report(Environment.CurrentDirectory, r.GetValue(reportSession), r.GetValue(format)!, r.GetValue(output), Console.Out)));
        root.Subcommands.Add(report);

        var commit = new Option<string>("--commit") { Description = "Commit to investigate (sha, tag or ref).", Required = true };
        var invOutput = new Option<string?>("--output", "-o") { Description = "Output file. Default: stdout (Markdown)." };
        var investigate = new Command("investigate", "Find the recorded sessions behind a commit and report the evidence.") { commit, invOutput };
        investigate.SetAction(r => Guard(() => Readers.Investigate(Environment.CurrentDirectory, r.GetValue(commit)!, r.GetValue(invOutput), Console.Out)));
        root.Subcommands.Add(investigate);

        var baseRef = new Option<string?>("--base") { Description = "Check what changed since the merge base with this ref (e.g. origin/main). Needs full git history. Default: every recorded session." };
        var headRef = new Option<string>("--head") { Description = "The end of the range. Default: HEAD.", DefaultValueFactory = _ => "HEAD" };
        var checkFormat = new Option<string>("--format") { Description = "text (default), md (for a pull request) or json (schema 1, for tools).", DefaultValueFactory = _ => "text" };
        var checkOutput = new Option<string?>("--output", "-o") { Description = "Write to this file instead of stdout." };
        var requireTrace = new Option<string?>("--require-trace") { Description = "Legacy (0.2-0.3): requirement ID regex; makes the requirement rule fail." };
        var requireTests = new Option<bool>("--require-tests") { Description = "Legacy (0.2-0.3): makes the tests rule fail." };
        var check = new Command("check", "CI gate: requirement IDs, fresh test evidence and recorded changes, by the rules in config.json. Exit code 0 passed, 1 a rule failed, 2 usage error.")
            { baseRef, headRef, checkFormat, checkOutput, requireTrace, requireTests };
        check.SetAction(r => CheckExit(() => Readers.Check(Environment.CurrentDirectory,
            new CheckOptions(r.GetValue(baseRef), r.GetValue(headRef)!, r.GetValue(requireTrace), r.GetValue(requireTests)),
            r.GetValue(checkFormat)!, r.GetValue(checkOutput), Console.Out, Ansi.Auto())));
        root.Subcommands.Add(check);

        var rtmBase = new Option<string?>("--base") { Description = "Changes since the merge base with this ref. Default: every recorded session." };
        var rtmHead = new Option<string>("--head") { Description = "The end of the range. Default: HEAD.", DefaultValueFactory = _ => "HEAD" };
        var rtmFormat = new Option<string>("--format") { Description = "md (default), csv (opens in Excel) or json.", DefaultValueFactory = _ => "md" };
        var rtmOutput = new Option<string?>("--output", "-o") { Description = "Write to this file instead of stdout." };
        var rtm = new Command("rtm", "Requirements traceability matrix: each requirement ID with its sessions, files, test evidence, status and commits.") { rtmBase, rtmHead, rtmFormat, rtmOutput };
        rtm.SetAction(r => CheckExit(() => Readers.Rtm(Environment.CurrentDirectory, new CheckOptions(r.GetValue(rtmBase), r.GetValue(rtmHead)!), r.GetValue(rtmFormat)!, r.GetValue(rtmOutput), Console.Out)));
        root.Subcommands.Add(rtm);

        var auditBase = new Option<string?>("--base") { Description = "Audit what changed since the merge base with this ref (e.g. origin/main). Default: every recorded session." };
        var auditHead = new Option<string>("--head") { Description = "The end of the range. Default: HEAD.", DefaultValueFactory = _ => "HEAD" };
        var auditOutput = new Option<string?>("--output", "-o") { Description = "Folder to write the package to. Default: bbx-audit-<commit>." };
        var audit = new Command("audit", "Write an evidence package for a change: check findings, requirements traceability, hash chain and anchor verification, and AI/human lines per changed file, as index.html, audit.json, rtm.csv and SHA256SUMS. Exit code 0 passed, 1 a check or integrity failure, 2 usage error.")
            { auditBase, auditHead, auditOutput };
        audit.SetAction(r => CheckExit(() => Readers.Audit(Environment.CurrentDirectory, new CheckOptions(r.GetValue(auditBase), r.GetValue(auditHead)!), r.GetValue(auditOutput), Console.Out)));
        root.Subcommands.Add(audit);

        var exportFormat = new Option<string>("--format") { Description = "agent-trace (https://agent-trace.dev).", Required = true };
        var exportSession = new Option<string?>("--session") { Description = "Only lines from this session (id or prefix)." };
        var exportBase = new Option<string?>("--base") { Description = "Only files changed since the merge base with this ref." };
        var exportHead = new Option<string?>("--head") { Description = "The end of the range and the revision recorded in the trace. Default: HEAD." };
        var exportOutput = new Option<string?>("--output", "-o") { Description = "Write to this file instead of stdout." };
        var export = new Command("export", "Export recorded AI edits in another format. agent-trace: an Agent Trace record with the lines bbx attributes to the agent.") { exportFormat, exportSession, exportBase, exportHead, exportOutput };
        export.SetAction(r => CheckExit(() => Readers.Export(Environment.CurrentDirectory, r.GetValue(exportFormat)!, new AgentTraceOptions(r.GetValue(exportSession), r.GetValue(exportBase), r.GetValue(exportHead)), r.GetValue(exportOutput), Console.Out)));
        root.Subcommands.Add(export);

        var summarizeSession = SessionArg();
        var summarize = new Command("summarize", "Write evidence summaries (.blackbox/summaries/<session>.json, no prompt text) for CI. Default: every session.") { summarizeSession };
        summarize.SetAction(r => Guard(() => Readers.Summarize(Environment.CurrentDirectory, r.GetValue(summarizeSession), Console.Out)));
        root.Subcommands.Add(summarize);

        var keyName = new Option<string>("--name") { Description = "Who this key belongs to; the public key's file name.", Required = true };
        var keygen = new Command("keygen", "Set up signed evidence summaries: create your private key (~/.bbx/signing-key.pem, or BBX_SIGNING_KEY) if there is none, and write its public key to .blackbox/keys/ for the team.") { keyName };
        keygen.SetAction(r => Guard(() => Readers.Keygen(Environment.CurrentDirectory, r.GetValue(keyName)!, Console.Out)));
        root.Subcommands.Add(keygen);

        var hook = new Command("hook","Record one Claude Code hook event from stdin (called by Claude Code).") { new Argument<string>("event") };
        root.Subcommands.Add(hook); // listed for --help; handled by the fast path in Main

        var guardCmd = new Command("guard", "Check one PreToolUse event from stdin against the guard rules; exit 2 blocks it (called by Claude Code).");
        root.Subcommands.Add(guardCmd); // listed for --help; handled by the fast path in Main

        return root;
    }

    public static int Verify(string dir, bool summaries = false)
    {
        var root = HookRecorder.FindRoot(dir);
        if (root is null)
        {
            Console.Error.WriteLine("No .blackbox/ found. Run 'bbx init' first.");
            return 1;
        }
        var store = new SessionStore(Path.Combine(root, HookRecorder.DirName));
        var results = store.AllSessionFiles().Select(ChainVerifier.VerifyFile).ToList();
        foreach (var r in results)
        {
            var name = r.Session ?? Path.GetFileNameWithoutExtension(r.File);
            Console.WriteLine(r.Ok ? $"OK    {name}  ({r.Records} records)" : $"FAIL  Session {name}: {r.Error}");
        }
        var broken = results.Count(r => !r.Ok);
        Console.WriteLine(broken == 0
            ? $"{results.Count} session(s) verified. Chains intact (tamper-evident, not tamper-proof)."
            : $"{broken} of {results.Count} session(s) failed verification.");

        var anchors = Anchors.Verify(root, SessionLog.LoadAll(root));
        var mismatched = anchors.Where(a => a.Problem is not null).ToList();
        foreach (var a in mismatched)
        {
            Console.WriteLine($"FAIL  Anchor in commit {a.Commit[..Math.Min(10, a.Commit.Length)]}: session {a.Anchor.Session}: {a.Problem}");
        }
        Console.WriteLine(anchors.Count == 0
            ? "No chain heads anchored in git history. 'bbx anchor --install-hook' adds them to future commits."
            : mismatched.Count == 0
                ? $"{anchors.Count} anchored chain head(s) in git history match the session logs."
                : $"{mismatched.Count} of {anchors.Count} anchored chain head(s) no longer match: the logs were changed after those commits.");
        var badSummaries = 0;
        if (summaries)
        {
            var logs = SessionLog.LoadAll(root).ToDictionary(l => SessionStore.SafeId(l.Id), StringComparer.Ordinal);
            var all = Summaries.Load(root);
            var trusted = SummarySigning.TrustedKeys(root, commit: null);
            foreach (var s in all)
            {
                var id = SessionStore.SafeId(s.S("session"));
                var problem = logs.TryGetValue(id, out var log) ? Summaries.Verify(s, log) : "no session log here to check it against";
                Console.WriteLine(problem is null ? $"OK    Summary {id}" : $"{(log is null ? "SKIP" : "FAIL")}  Summary {id}: {problem}");
                var signature = SummarySigning.Check(s, trusted);
                Console.WriteLine(signature.State switch
                {
                    "valid" => $"      signed by {signature.Signer}",
                    "invalid" => $"FAIL  Summary {id}: changed after {signature.Signer} signed it",
                    "unknown" => "      signed by a key that is not in .blackbox/keys/",
                    _ => "      not signed",
                });
                badSummaries += (problem is not null && log is not null) || signature.State == "invalid" ? 1 : 0;
            }
            Console.WriteLine($"{all.Count} summary(ies) checked, {badSummaries} failed.");
        }
        return broken == 0 && mismatched.Count == 0 && badSummaries == 0 ? 0 : 1;
    }

    public static int Anchor(string dir, string? messageFile, bool installHook, bool local)
    {
        if (messageFile is not null)
        {
            // Called from the git hook: never fail the commit.
            try
            {
                if (HookRecorder.FindRoot(dir) is { } r)
                {
                    Anchors.AddToMessage(r, messageFile);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception or System.Text.Json.JsonException)
            {
                // best effort
            }
            return 0;
        }
        return Guard(() =>
        {
            var root = HookRecorder.FindRoot(dir) ?? throw new InvalidOperationException("No .blackbox/ found. Run 'bbx init' first.");
            if (installHook)
            {
                var command = local && Environment.ProcessPath is { } exe ? exe.Replace('\\', '/') : "bbx";
                var path = Anchors.InstallHook(root, command);
                Console.WriteLine($"Installed {path}.");
                Console.WriteLine("Commits that include .blackbox/sessions/ now carry a Blackbox-Head trailer; 'bbx verify' checks them.");
                return 0;
            }
            var heads = Anchors.StagedHeads(root);
            if (heads.Count == 0)
            {
                Console.WriteLine("No session logs staged. Stage .blackbox/sessions/ first.");
                return 0;
            }
            foreach (var h in heads)
            {
                Console.WriteLine($"{Anchors.Key}: {Anchors.Format(h)}");
            }
            return 0;
        });
    }
}
