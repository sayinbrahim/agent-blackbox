using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Blackbox.Core;
using Blackbox.Report;

namespace Blackbox.Cli;

/// <summary>ANSI colors, off when NO_COLOR is set or output is redirected.</summary>
public sealed class Ansi(bool enabled)
{
    public static Ansi Auto() => new(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR")) && !Console.IsOutputRedirected);

    public string Dim(string s) => Wrap("2", s);
    public string Bold(string s) => Wrap("1", s);
    public string Red(string s) => Wrap("31", s);
    public string Green(string s) => Wrap("32", s);
    public string Amber(string s) => Wrap("33", s);

    private string Wrap(string code, string s) => enabled ? $"\u001b[{code}m{s}\u001b[0m" : s;
}

/// <summary>The read-side commands. Each returns an exit code and writes to the given writer.</summary>
public static class Readers
{
    public static (string Root, BlackboxConfig Config, List<SessionLog> Sessions) Open(string dir)
    {
        var root = HookRecorder.FindRoot(dir) ?? throw new InvalidOperationException("No .blackbox/ found. Run 'bbx init' first.");
        var config = BlackboxConfig.Load(Path.Combine(root, HookRecorder.DirName, "config.json"));
        return (root, config, SessionLog.LoadAll(root));
    }

    public static int Sessions(string dir, TextWriter o, Ansi c)
    {
        var (_, config, sessions) = Open(dir);
        if (sessions.Count == 0)
        {
            o.WriteLine("No recorded sessions yet.");
            return 0;
        }
        o.WriteLine(c.Dim($"{"START (UTC)",-20} {"DURATION",-9} {"SESSION",-9} {"PROMPTS",7} {"TOOLS",6} {"FILES",6}  {"CHAIN",-9} VERIFICATION"));
        foreach (var s in sessions)
        {
            var a = new SessionAnalysis(s, config);
            var chain = s.Verify.Ok ? c.Green("ok".PadRight(9)) : c.Red("TAMPERED ");
            o.WriteLine($"{s.Start.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),-20} {Duration(a.Duration),-9} {s.ShortId,-9} {a.PromptCount,7} {a.ToolCalls,6} {a.Files.Count,6}  {chain} {Freshness(a.Freshness, c)}");
        }
        return 0;
    }

    public static int Timeline(string dir, string? session, TextWriter o, Ansi c)
    {
        var (_, config, sessions) = Open(dir);
        var a = new SessionAnalysis(SessionLog.Find(sessions, session), config);
        var s = a.Session;
        o.WriteLine(c.Bold($"Session {s.Id}"));
        o.WriteLine(c.Dim($"{s.Start.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC · {Duration(a.Duration)} · branch {s.Branch ?? "unknown"} · {a.PromptCount} prompts · {a.ToolCalls} tool calls · {a.Files.Count} files · {a.Errors} errors"));
        o.WriteLine($"Chain: {(s.Verify.Ok ? c.Green($"verified ({s.Verify.Records} records)") : c.Red("TAMPERED: " + s.Verify.Error))}");
        o.WriteLine($"Verification: {Freshness(a.Freshness, c)}  {c.Dim(a.Freshness.Message)}");
        if (a.Freshness.State == VerificationState.Stale)
        {
            o.WriteLine(c.Amber("⚠ " + a.Freshness.Message));
        }
        if (a.GuardSummary is { } guard)
        {
            o.WriteLine($"Guard: {guard}");
        }
        foreach (var g in a.Groups)
        {
            o.WriteLine();
            o.WriteLine(g.Prompt is { } p
                ? c.Amber($"#{g.Number} {SessionAnalysis.Clock(p)} ") + (SessionAnalysis.RequirementIds(p, config) is { Count: > 0 } ids ? c.Bold($"[{string.Join(", ", ids)}] ") : "") + c.Bold(SessionAnalysis.OneLine(SessionAnalysis.Describe(p), 110))
                : c.Amber(g.Resumed ? "(resumed, no prompt yet)" : "(before first prompt)"));
            foreach (var r in g.Actions)
            {
                var failed = r.Event() == "PostToolUseFailure" || r.Kind() == "ToolBlocked";
                var system = r.Kind() is "SessionStarted" or "SessionEnded" or "AgentStopped" || r.IsNotification();
                var mark = r.Kind() == "GuardBlocked" ? c.Red("⛔") : r.Kind() is "GuardGaveUp" or "GuardWarned" ? c.Amber("⚠") : failed ? c.Red("✖") : system ? c.Dim("·") : c.Green("✔");
                var text = SessionAnalysis.Describe(r);
                o.WriteLine($"  {c.Dim(SessionAnalysis.Clock(r))} {mark} {(failed ? c.Red(text) : system ? c.Dim(text) : text)}");
            }
        }
        if (a.Anomalies.Count > 0)
        {
            o.WriteLine();
            o.WriteLine(c.Bold("Anomalies"));
            foreach (var an in a.Anomalies)
            {
                o.WriteLine($"  {c.Amber(an.Kind)} {an.Message}");
            }
        }
        return 0;
    }

    public static int Blame(string dir, string target, TextWriter o, Ansi c)
    {
        var (root, _, sessions) = Open(dir);
        var (file, line) = SplitLine(target);
        var full = Path.GetFullPath(file, dir);
        if (!File.Exists(full))
        {
            throw new InvalidOperationException($"File not found: {file}");
        }
        var rel = Path.GetRelativePath(root, full).Replace('\\', '/');
        var result = Provenance.Blame(root, rel, sessions);

        if (line is { } n)
        {
            var l = result.Lines.FirstOrDefault(x => x.Number == n) ?? throw new InvalidOperationException($"{rel} has {result.Lines.Count} lines.");
            if (l.Trivial)
            {
                o.WriteLine($"Line {n}: blank or punctuation only; not attributed.");
            }
            else if (l.Origin is { } origin)
            {
                var r = origin.Record;
                o.WriteLine(c.Bold($"Line {n}: AI-written"));
                o.WriteLine($"  Session : {origin.Session.Start.UtcDateTime:yyyy-MM-dd HH:mm} ({origin.Session.ShortId})");
                o.WriteLine($"  Prompt  : {(origin.Prompt is { } p ? $"#{origin.Session.PromptNumber(p)} \"{SessionAnalysis.OneLine(SessionAnalysis.Describe(p), 100)}\"" : "(no prompt recorded)")}");
                o.WriteLine($"  Tool    : {r.S("tool")} at {SessionAnalysis.Clock(r)}");
                o.WriteLine("  Status  : unchanged since");
            }
            else
            {
                o.WriteLine(c.Bold($"Line {n}: human-written or changed after the agent wrote it"));
                o.WriteLine("  No recorded agent edit added this exact line.");
            }
            o.WriteLine(c.Dim($"  {l.Text.Trim()}"));
            return 0;
        }

        o.WriteLine(c.Bold($"{rel}: {result.AiPercent}% AI, {100 - result.AiPercent}% human") + c.Dim($"  ({result.AiLines} of {result.Counted} non-trivial lines)"));
        if (result.FileNote is not null)
        {
            o.WriteLine(c.Dim(result.FileNote));
        }
        foreach (var l in result.Lines)
        {
            var tag = l.Trivial ? "        " : l.Origin is { } org ? c.Amber($"AI {(org.Prompt is { } p ? "#" + org.Session.PromptNumber(p) : "?"),-4} ") : c.Dim("human   ");
            o.WriteLine($"{c.Dim(l.Number.ToString(CultureInfo.InvariantCulture).PadLeft(5))} {tag}{l.Text}");
        }
        return 0;
    }

    /// <summary>Machine-readable blame for editors: only AI-written lines are listed, everything else is human or trivial.</summary>
    public static int BlameJson(string dir, string file, TextWriter o)
    {
        var (root, _, sessions) = Open(dir);
        var full = Path.GetFullPath(SplitLine(file).File, dir);
        if (!File.Exists(full))
        {
            throw new InvalidOperationException($"File not found: {file}");
        }
        var rel = Path.GetRelativePath(root, full).Replace('\\', '/');
        var result = Provenance.Blame(root, rel, sessions);
        var lines = new JsonArray();
        foreach (var l in result.Lines.Where(l => l.Origin is not null))
        {
            var origin = l.Origin!;
            lines.Add((JsonNode)new JsonObject
            {
                ["line"] = l.Number,
                ["session"] = origin.Session.Id,
                ["session_start"] = origin.Session.Start.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                ["prompt"] = origin.Prompt is { } p ? origin.Session.PromptNumber(p) : null,
                ["prompt_text"] = origin.Prompt is { } q ? SessionAnalysis.OneLine(SessionAnalysis.Describe(q), 300) : null,
                ["tool"] = origin.Record.S("tool"),
                ["ts"] = origin.Record.S("ts"),
            });
        }
        var json = new JsonObject
        {
            ["file"] = rel,
            ["ai_lines"] = result.AiLines,
            ["human_lines"] = result.HumanLines,
            ["ai_percent"] = result.AiPercent,
            ["note"] = result.FileNote,
            ["lines"] = lines,
        };
        o.WriteLine(json.ToJsonString());
        return 0;
    }

    public static int Report(string dir, string? session, string format, string? output, TextWriter o)
    {
        var (_, config, sessions) = Open(dir);
        var a = new SessionAnalysis(SessionLog.Find(sessions, session), config);
        if (format == "md")
        {
            var md = MarkdownReport.Render(a, Program.Version);
            if (output is null)
            {
                o.Write(md);
            }
            else
            {
                File.WriteAllText(output, md, new UTF8Encoding(false));
                o.WriteLine($"Wrote {output}");
            }
            return 0;
        }
        if (format != "html")
        {
            throw new InvalidOperationException("--format must be html or md");
        }
        output ??= Path.Combine(dir, $"bbx-report-{a.Session.ShortId}.html");
        File.WriteAllText(output, HtmlReport.Render(a, Program.Version), new UTF8Encoding(false));
        o.WriteLine($"Wrote {output}");
        return 0;
    }

    /// <summary>The CI gate. Exit code 1 when a rule fails or a session log fails chain verification.</summary>
    /// <summary>bbx check. Returns 0 (passed, maybe with warnings) or 1 (a fail finding). Usage errors throw; the caller exits 2.</summary>
    public static int Check(string dir, CheckOptions options, string format, string? output, TextWriter o, Ansi c)
    {
        var root = HookRecorder.FindRoot(dir) ?? throw new InvalidOperationException("No .blackbox/ found. Run 'bbx init' first.");
        var config = BlackboxConfig.Load(Path.Combine(root, HookRecorder.DirName, "config.json"));
        var report = Checker.Run(root, config, options);
        var text = format switch
        {
            "json" => report.ToJson().ToJsonString() + "\n",
            "md" => CheckMarkdown(report),
            "text" => CheckText(report, c),
            _ => throw new InvalidOperationException($"Unknown --format '{format}'. Use text, md or json."),
        };
        if (output is null)
        {
            o.Write(text);
        }
        else
        {
            File.WriteAllText(output, text, new UTF8Encoding(false));
            o.WriteLine($"Wrote {output}");
        }
        return report.Passed ? 0 : 1;
    }

    private const string NoEvidence =
        "No evidence: no session logs and no summaries in .blackbox/. If bbx runs with --private, or .blackbox/summaries/ isn't committed, " +
        "CI can't see the evidence. Run 'bbx summarize' and commit .blackbox/summaries/.";

    private static string Short(string? id) => id is { Length: > 8 } ? id[..8] : id ?? "?";

    private static string CheckText(CheckReport r, Ansi c)
    {
        var o = new StringWriter();
        var scope = r.Base is null ? "all recorded sessions" : $"since {r.Base} (merge base {r.MergeBase![..7]})";
        o.WriteLine(c.Bold("bbx check") + c.Dim($" · {scope} · evidence: {r.Evidence} · {r.Files.Count} file(s), {r.Sessions.Count} session(s)"));
        o.WriteLine(c.Dim("Rules: " + string.Join(" ", r.Rules.Select(kv => $"{kv.Key}={kv.Value}"))));
        if (r.Evidence == "none")
        {
            o.WriteLine(c.Amber(NoEvidence));
        }
        if (r.Files.Count > 0)
        {
            var w = Math.Max(4, r.Files.Max(f => f.Path.Length));
            o.WriteLine();
            o.WriteLine(c.Dim($"  {"FILE".PadRight(w)}  {"MATCH",-6}  {"SESSIONS",-18}  REQUIREMENTS"));
            foreach (var f in r.Files)
            {
                o.WriteLine($"  {f.Path.PadRight(w)}  {f.Match,-6}  {string.Join(",", f.Sessions.Select(Short)),-18}  {(f.RequirementIds.Count == 0 ? "-" : string.Join(",", f.RequirementIds))}");
            }
        }
        if (r.Sessions.Count > 0)
        {
            o.WriteLine();
            o.WriteLine(c.Dim($"  {"SESSION",-9}  {"VERIFICATION",-12}  {"PROMPTS",7}  {"GUARD",5}  REQUIREMENTS"));
            foreach (var s in r.Sessions)
            {
                var ids = (s["requirement_ids"] as System.Text.Json.Nodes.JsonArray ?? []).Select(n => n!.GetValue<string>()).ToList();
                o.WriteLine($"  {Short(s.S("session")),-9}  {s.S("verification"),-12}  {s.I("prompts"),7}  {s.O("guard").I("blocks") ?? 0,5}  {(ids.Count == 0 ? "-" : string.Join(",", ids))}");
            }
        }
        o.WriteLine();
        foreach (var f in r.Findings)
        {
            o.WriteLine((f.Level == "fail" ? c.Red("FAIL  ") : c.Amber("WARN  ")) + $"{f.Rule}: {f.Message}");
        }
        if (r.Passed)
        {
            o.WriteLine(c.Green("PASS  ") + (r.Findings.Count == 0 ? "No findings." : "No rule failed (warnings above)."));
        }
        return o.ToString();
    }

    private static string CheckMarkdown(CheckReport r)
    {
        var sb = new StringBuilder();
        var failed = r.Findings.Where(f => f.Level == "fail").Select(f => f.Rule).Distinct().ToList();
        sb.AppendLine(r.Passed ? "### ✔ bbx check passed" : $"### ✖ bbx check failed ({string.Join(", ", failed)})").AppendLine();
        if (r.Evidence == "none")
        {
            sb.AppendLine(NoEvidence).AppendLine();
        }
        if (r.Sessions.Count > 0)
        {
            sb.AppendLine("| Session | Prompts | Requirements | Verification | Guard blocks |").AppendLine("|---|---|---|---|---|");
            foreach (var s in r.Sessions)
            {
                var ids = (s["requirement_ids"] as System.Text.Json.Nodes.JsonArray ?? []).Select(n => n!.GetValue<string>());
                sb.AppendLine($"| {MarkdownEscape.Code(Short(s.S("session")))} | {s.I("prompts")} | {MarkdownEscape.Text(string.Join(", ", ids))} | {MarkdownEscape.Text(s.S("verification"))} | {s.O("guard").I("blocks") ?? 0} |");
            }
            sb.AppendLine();
        }
        // Repo content (paths, IDs) goes through MarkdownEscape: this text lands in a PR comment. At most 10 findings per rule.
        foreach (var rule in r.Findings.GroupBy(f => f.Rule))
        {
            foreach (var f in rule.Take(10))
            {
                var text = f.File is not null && f.Message.StartsWith(f.File + ": ", StringComparison.Ordinal)
                    ? MarkdownEscape.Code(f.File) + ": " + MarkdownEscape.Text(f.Message[(f.File.Length + 2)..])
                    : MarkdownEscape.Text(f.Message);
                sb.AppendLine($"- {(f.Level == "fail" ? "✖ **fail**" : "⚠ warn")} · `{rule.Key}`: {text}");
            }
            if (rule.Count() > 10)
            {
                sb.AppendLine($"- … +{rule.Count() - 10} more `{rule.Key}` findings");
            }
        }
        if (r.Findings.Count > 0)
        {
            sb.AppendLine();
        }
        sb.AppendLine($"Rules: {string.Join(", ", r.Rules.Select(kv => $"`{kv.Key}={kv.Value}`"))} · evidence: {r.Evidence}");
        return sb.ToString();
    }

    public static int Rtm(string dir, CheckOptions options, string format, string? output, TextWriter o)
    {
        var root = HookRecorder.FindRoot(dir) ?? throw new InvalidOperationException("No .blackbox/ found. Run 'bbx init' first.");
        var config = BlackboxConfig.Load(Path.Combine(root, HookRecorder.DirName, "config.json"));
        var report = Blackbox.Core.Rtm.Build(root, config, options);
        byte[] bytes = format switch
        {
            "md" => Encoding.UTF8.GetBytes(Blackbox.Core.Rtm.Markdown(report)),
            "csv" => Blackbox.Core.Rtm.Csv(report),
            "json" => Encoding.UTF8.GetBytes(Blackbox.Core.Rtm.Json(report).ToJsonString() + "\n"),
            _ => throw new InvalidOperationException($"Unknown --format '{format}'. Use md, csv or json."),
        };
        Emit(bytes, output, o);
        return 0;
    }

    private static readonly string[] AuditFiles = ["index.html", "audit.json", "rtm.csv", "SHA256SUMS"];

    /// <summary>bbx audit: writes the evidence package to a folder. 0 when check passed and integrity holds, 1 otherwise; usage errors throw.</summary>
    public static int Audit(string dir, CheckOptions options, string? output, TextWriter o)
    {
        var root = HookRecorder.FindRoot(dir) ?? throw new InvalidOperationException("No .blackbox/ found. Run 'bbx init' first.");
        var config = BlackboxConfig.Load(Path.Combine(root, HookRecorder.DirName, "config.json"));
        var report = Blackbox.Core.Audit.Build(root, config, options);
        output ??= Path.Combine(dir, "bbx-audit-" + (report.HeadCommit is { Length: >= 10 } h ? h[..10] : "worktree"));
        // Only an empty folder or an earlier package gets (over)written: never someone else's files.
        if (Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any(e => !AuditFiles.Contains(Path.GetFileName(e))))
        {
            throw new InvalidOperationException($"{output} already has other files in it. Choose an empty folder with -o.");
        }
        Directory.CreateDirectory(output);

        var now = DateTimeOffset.UtcNow;
        var files = new List<(string Name, byte[] Bytes)>
        {
            ("audit.json", Indented(Blackbox.Core.Audit.Json(report, Program.Version, now))),
            ("rtm.csv", Blackbox.Core.Rtm.Csv(report.Rtm)),
        };
        files.Add(("index.html", Encoding.UTF8.GetBytes(AuditHtml.Render(report, Program.Version, now, [.. AuditFiles]))));
        foreach (var (name, bytes) in files)
        {
            File.WriteAllBytes(Path.Combine(output, name), bytes);
        }
        File.WriteAllText(Path.Combine(output, "SHA256SUMS"), Blackbox.Core.Audit.Sha256Sums(files), new UTF8Encoding(false));

        o.WriteLine($"Check: {(report.Check.Passed ? "PASSED" : "FAILED")} ({report.Check.Findings.Count} finding(s))");
        o.WriteLine($"Integrity: {(report.IntegrityOk ? "OK" : "BROKEN")} ({report.Chains.Count(c => c.Ok)}/{report.Chains.Count} chain(s) intact, {report.Anchors.Count} anchor(s))");
        o.WriteLine($"Requirements: {report.Rtm.Rows.Count}; AI changes without one: {report.Rtm.Unlinked.Count}");
        o.WriteLine($"Wrote {Path.Combine(output, "index.html")} (and audit.json, rtm.csv, SHA256SUMS)");
        return report.Passed ? 0 : 1;
    }

    private static byte[] Indented(JsonObject json)
    {
        using var ms = new MemoryStream();
        using (var w = new System.Text.Json.Utf8JsonWriter(ms, new System.Text.Json.JsonWriterOptions { Indented = true }))
        {
            json.WriteTo(w);
        }
        ms.WriteByte((byte)'\n');
        return ms.ToArray();
    }

    public static int Export(string dir, string format, AgentTraceOptions options, string? output, TextWriter o)
    {
        if (format != "agent-trace")
        {
            throw new InvalidOperationException($"Unknown --format '{format}'. Use agent-trace.");
        }
        var root = HookRecorder.FindRoot(dir) ?? throw new InvalidOperationException("No .blackbox/ found. Run 'bbx init' first.");
        var config = BlackboxConfig.Load(Path.Combine(root, HookRecorder.DirName, "config.json"));
        Emit(Encoding.UTF8.GetBytes(AgentTrace.Export(root, config, options, Program.Version, DateTimeOffset.UtcNow).ToJsonString() + "\n"), output, o);
        return 0;
    }

    /// <summary>A file gets the bytes as they are (the CSV keeps its BOM for Excel); stdout gets the text without a BOM.</summary>
    private static void Emit(byte[] bytes, string? output, TextWriter o)
    {
        if (output is null)
        {
            var bom = new UTF8Encoding(true).GetPreamble();
            o.Write(Encoding.UTF8.GetString(bytes.AsSpan().StartsWith(bom) ? bytes[bom.Length..] : bytes));
        }
        else
        {
            File.WriteAllBytes(output, bytes);
            o.WriteLine($"Wrote {output}");
        }
    }

    public static int Summarize(string dir, string? session, TextWriter o)
    {
        var (root, config, sessions) = Open(dir);
        var targets = session is null ? sessions.Where(s => s.Records.Count > 0).ToList() : [SessionLog.Find(sessions, session)];
        using var key = SummarySigning.LoadPrivateKey(SummarySigning.PrivateKeyPath());
        foreach (var s in targets)
        {
            o.WriteLine($"Wrote {Path.GetRelativePath(root, Summaries.Write(root, s, config, key)).Replace('\\', '/')}");
        }
        if (targets.Count == 0)
        {
            o.WriteLine("No recorded sessions yet.");
        }
        return 0;
    }

    public static int Keygen(string dir, string name, TextWriter o)
    {
        var (root, _, _) = Open(dir);
        var path = SummarySigning.PrivateKeyPath();
        using var key = SummarySigning.LoadOrCreatePrivateKey(path, out var created);
        var pub = SummarySigning.WritePublicKey(root, name, key);
        o.WriteLine(created ? $"Created your signing key: {path} (keep it private, never commit it)" : $"Using your existing signing key: {path}");
        o.WriteLine($"Wrote {Path.GetRelativePath(root, pub).Replace('\\', '/')}. Commit it and merge it to the base branch; bbx check trusts only keys that are already there.");
        o.WriteLine("Summaries are signed from now on. To require it in CI, set \"signature\": \"fail\" under \"check\" in .blackbox/config.json.");
        return 0;
    }

    public static int Investigate(string dir, string commit, string? output, TextWriter o)
    {
        var (root, config, sessions) = Open(dir);
        var inv = Investigator.Investigate(root, commit, sessions);
        var md = MarkdownReport.RenderInvestigation(inv, config, Program.Version);
        if (output is null)
        {
            o.Write(md);
        }
        else
        {
            File.WriteAllText(output, md, new UTF8Encoding(false));
            o.WriteLine($"Wrote {output}");
        }
        return 0;
    }

    /// <summary>"src/a.cs:57" → (src/a.cs, 57). A drive letter colon ("C:\x") is not a line suffix.</summary>
    public static (string File, int? Line) SplitLine(string target)
    {
        var i = target.LastIndexOf(':');
        return i > 1 && int.TryParse(target.AsSpan(i + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var n)
            ? (target[..i], n)
            : (target, null);
    }

    private static string Freshness(Freshness f, Ansi c) => f.State switch
    {
        VerificationState.Verified => c.Green(f.Label),
        VerificationState.Failed => c.Red(f.Label),
        _ => c.Amber(f.Label),
    };

    private static string Duration(TimeSpan d) =>
        d.TotalHours >= 1 ? $"{(int)d.TotalHours}h{d.Minutes:00}m" : d.TotalMinutes >= 1 ? $"{(int)d.TotalMinutes}m{d.Seconds:00}s" : $"{d.Seconds}s";
}
