using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Blackbox.Core;

public sealed record RtmRow(string Requirement, IReadOnlyList<string> Sessions, IReadOnlyList<string> Files, string TestEvidence, string Status, IReadOnlyList<string> Commits);

public sealed record RtmUnlinked(string File, IReadOnlyList<string> Sessions);

public sealed record RtmReport(string? Base, string Head, IReadOnlyList<RtmRow> Rows, IReadOnlyList<RtmUnlinked> Unlinked);

/// <summary>
/// Requirements traceability matrix: one row per requirement ID, from the same matching as <c>bbx check</c> (no second implementation).
/// It links IDs to recorded AI activity and test evidence; it does not show that a requirement is met.
/// </summary>
public static class Rtm
{
    public const string Note = "This matrix links requirement IDs to recorded AI activity and test evidence. It is not a DO-178C trace matrix and does not show that requirements are met.";

    private static readonly string[] Worst = ["FAILED", "STALE", "UNVERIFIED", "PARTIAL", "VERIFIED"];

    public static RtmReport Build(string root, BlackboxConfig config, CheckOptions options) =>
        Build(root, config, options, Checker.Run(root, config, options));

    /// <summary>From a check report already run with the same options (bbx audit needs both).</summary>
    public static RtmReport Build(string root, BlackboxConfig config, CheckOptions options, CheckReport report)
    {
        var summaries = report.Sessions.ToDictionary(s => s.S("session")!, StringComparer.Ordinal);
        var rows = new List<RtmRow>();
        foreach (var id in report.Files.SelectMany(f => f.RequirementIds).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var files = report.Files.Where(f => f.RequirementIds.Contains(id)).ToList();
            var sessions = files.SelectMany(f => f.Sessions).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            var linked = sessions.Select(s => summaries.GetValueOrDefault(s)).OfType<JsonObject>().ToList();
            var status = linked.Select(s => s.S("verification") ?? "UNVERIFIED").OrderBy(v => Array.IndexOf(Worst, v) is var i && i < 0 ? 2 : i).FirstOrDefault() ?? "UNVERIFIED";
            var commits = report.MergeBase is null ? [] : Investigator.Git(root, ["log", "--format=%h", $"{report.MergeBase}..{options.Head}", "--", .. files.Select(f => f.Path)])
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            rows.Add(new(id, sessions, [.. files.Select(f => f.Path)], Evidence(linked), status, commits));
        }
        var unlinked = report.Files.Where(f => f.RequirementIds.Count == 0 && f.Sessions.Count > 0).Select(f => new RtmUnlinked(f.Path, f.Sessions)).ToList();
        return new(options.Base, options.Head, rows, unlinked);
    }

    /// <summary>The latest passing test run of the linked sessions, e.g. "dotnet test: 42 passed (15:52)", or "—".</summary>
    private static string Evidence(IEnumerable<JsonObject> sessions)
    {
        var last = sessions.SelectMany(s => (s["tests"] as JsonArray ?? []).OfType<JsonObject>())
            .Where(t => t.B("success") == true)
            .OrderBy(t => t.S("ts"), StringComparer.Ordinal)
            .LastOrDefault();
        if (last is null)
        {
            return "—";
        }
        var passed = last.O("counts").I("p") is { } p ? $" {p} passed" : " passed";
        var time = DateTimeOffset.TryParse(last.S("ts"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var ts) ? ts.UtcDateTime.ToString(" (HH:mm)", CultureInfo.InvariantCulture) : "";
        return $"{last.S("command")}:{passed}{time}"; // plain text: Markdown output escapes it, CSV quotes it
    }

    public static string Markdown(RtmReport r)
    {
        static string Short(string s) => s.Length > 8 ? s[..8] : s;
        static string Files(IEnumerable<string> files) => string.Join(", ", files.Select(MarkdownEscape.Code));
        var sb = new StringBuilder();
        sb.AppendLine("## Requirements traceability").AppendLine();
        sb.AppendLine($"> {Note}").AppendLine();
        sb.AppendLine(r.Base is null ? "Scope: every recorded session." : $"Scope: changes from {MarkdownEscape.Code(r.Base)} to {MarkdownEscape.Code(r.Head)}.").AppendLine();
        if (r.Rows.Count == 0)
        {
            sb.AppendLine("No requirement IDs found in the prompts, branches or commits behind these changes.").AppendLine();
        }
        else
        {
            sb.AppendLine("| Requirement | Sessions | Files changed | Test evidence | Status | Commits |").AppendLine("|---|---|---|---|---|---|");
            foreach (var row in r.Rows)
            {
                sb.AppendLine($"| {MarkdownEscape.Text(row.Requirement)} | {string.Join(", ", row.Sessions.Select(s => MarkdownEscape.Code(Short(s))))} | {Files(row.Files)} | {MarkdownEscape.Text(row.TestEvidence)} | {row.Status} | {(row.Commits.Count == 0 ? "—" : string.Join(", ", row.Commits.Select(MarkdownEscape.Code)))} |");
            }
            sb.AppendLine();
        }
        if (r.Unlinked.Count > 0)
        {
            sb.AppendLine("### AI changes without a requirement").AppendLine();
            foreach (var u in r.Unlinked)
            {
                sb.AppendLine($"- {MarkdownEscape.Code(u.File)} ({string.Join(", ", u.Sessions.Select(s => MarkdownEscape.Code(Short(s))))})");
            }
        }
        return sb.ToString();
    }

    /// <summary>UTF-8 with BOM and CRLF, RFC 4180 quoting: what Excel opens without an import dialog.</summary>
    public static byte[] Csv(RtmReport r)
    {
        static string F(string s) => s.IndexOfAny([',', '"', '\r', '\n']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
        var sb = new StringBuilder("Requirement,Sessions,Files changed,Test evidence,Status,Commits\r\n");
        foreach (var row in r.Rows)
        {
            sb.Append(string.Join(",", F(row.Requirement), F(string.Join("; ", row.Sessions)), F(string.Join("; ", row.Files)), F(row.TestEvidence), F(row.Status), F(string.Join("; ", row.Commits)))).Append("\r\n");
        }
        foreach (var u in r.Unlinked)
        {
            sb.Append(string.Join(",", "(none)", F(string.Join("; ", u.Sessions)), F(u.File), "", "", "")).Append("\r\n");
        }
        return [.. new UTF8Encoding(true).GetPreamble(), .. Encoding.UTF8.GetBytes(sb.ToString())];
    }

    public static JsonObject Json(RtmReport r) => new()
    {
        ["schema"] = 1,
        ["note"] = Note,
        ["base"] = r.Base,
        ["head"] = r.Head,
        ["requirements"] = new JsonArray([.. r.Rows.Select(row => (JsonNode)new JsonObject
        {
            ["id"] = row.Requirement,
            ["sessions"] = Arr(row.Sessions),
            ["files"] = Arr(row.Files),
            ["test_evidence"] = row.TestEvidence,
            ["status"] = row.Status,
            ["commits"] = Arr(row.Commits),
        })]),
        ["unlinked"] = new JsonArray([.. r.Unlinked.Select(u => (JsonNode)new JsonObject { ["file"] = u.File, ["sessions"] = Arr(u.Sessions) })]),
    };

    private static JsonArray Arr(IEnumerable<string> items) => new([.. items.Select(i => (JsonNode)i)]);
}

/// <param name="Session">Only lines from this session (id or prefix).</param>
/// <param name="Base">Only files changed since the merge base with this ref.</param>
public sealed record AgentTraceOptions(string? Session, string? Base, string? Head);

/// <summary>
/// Agent Trace export (https://agent-trace.dev, spec 0.1.0, checked 2026-12-03; validated against schemas/v1/trace-record.json).
/// Ranges are the lines bbx blame attributes to recorded agent edits, in the working tree; trivial lines (braces, blanks)
/// between or after them join the range. Prompt text is never exported.
/// </summary>
public static class AgentTrace
{
    // The spec's examples say "0.1.0", but the published schema only accepts major.minor.
    public const string Version = "0.1";

    public static JsonObject Export(string root, BlackboxConfig config, AgentTraceOptions options, string bbxVersion, DateTimeOffset now)
    {
        var logs = SessionLog.LoadAll(root).Where(l => l.Records.Count > 0).ToList();
        var head = options.Head ?? "HEAD";
        string? revision = null;
        try
        {
            revision = Investigator.Git(root, "rev-parse", "--verify", head + "^{commit}").Trim();
        }
        catch (InvalidOperationException)
        {
            // not a git repository or no commit yet: vcs is optional
        }

        IEnumerable<string> paths;
        if (options.Base is not null)
        {
            var mergeBase = Investigator.Git(root, "merge-base", options.Base, head).Trim();
            paths = Investigator.Git(root, "diff", "--name-only", "--no-renames", mergeBase, head).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
        else
        {
            paths = logs.SelectMany(l => l.Records.Where(r => r.IsFileChange()).Select(r => r.O("data").S("file"))).OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        }

        var files = new JsonArray();
        var used = new HashSet<SessionLog>();
        foreach (var path in paths.Where(p => !p.StartsWith("<outside>", StringComparison.Ordinal) && !config.IsIgnored(p) && File.Exists(Path.Combine(root, p))))
        {
            var blame = Provenance.Blame(root, path, logs);
            var conversations = new JsonArray();
            foreach (var (session, ranges) in Ranges(blame).Where(x => options.Session is null || x.Session.Id.StartsWith(options.Session, StringComparison.Ordinal)))
            {
                used.Add(session);
                var contributor = new JsonObject { ["type"] = "ai" };
                if (ModelId(session.StartRecord.O("data").S("model")) is { } model)
                {
                    contributor["model_id"] = model;
                }
                conversations.Add((JsonNode)new JsonObject
                {
                    ["contributor"] = contributor,
                    ["ranges"] = new JsonArray([.. ranges.Select(r => (JsonNode)new JsonObject { ["start_line"] = r.Start, ["end_line"] = r.End })]),
                    ["related"] = new JsonArray(new JsonObject { ["type"] = "session", ["url"] = "urn:agent-blackbox:session:" + session.Id }),
                });
            }
            if (conversations.Count > 0)
            {
                files.Add((JsonNode)new JsonObject { ["path"] = path, ["conversations"] = conversations });
            }
        }

        var record = new JsonObject
        {
            ["version"] = Version,
            ["id"] = Guid.NewGuid().ToString(),
            ["timestamp"] = now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
        };
        if (revision is not null)
        {
            record["vcs"] = new JsonObject { ["type"] = "git", ["revision"] = revision };
        }
        record["tool"] = new JsonObject { ["name"] = "agent-blackbox", ["version"] = bbxVersion };
        record["files"] = files;
        record["metadata"] = new JsonObject
        {
            ["dev.agent-blackbox"] = new JsonObject
            {
                ["ranges"] = "Lines bbx blame attributes to recorded agent edits, in the working tree at export time.",
                ["sessions"] = new JsonArray([.. used.OrderBy(s => s.Start).Select(s => (JsonNode)new JsonObject
                {
                    ["id"] = s.Id,
                    ["verification"] = SessionAnalysis.ComputeFreshness(s.Records, config).Label,
                    ["requirement_ids"] = new JsonArray([.. s.Prompts.SelectMany(p => SessionAnalysis.RequirementIds(p, config)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(i => (JsonNode)i)]),
                })]),
            },
        };
        return record;
    }

    /// <summary>Contiguous runs of a session's lines; trivial lines extend the run they sit in, another author's line ends it.</summary>
    private static IEnumerable<(SessionLog Session, List<(int Start, int End)> Ranges)> Ranges(BlameResult blame)
    {
        var bySession = new Dictionary<SessionLog, List<(int Start, int End)>>();
        SessionLog? current = null;
        int start = 0, end = 0;
        void Close()
        {
            if (current is not null)
            {
                (bySession.TryGetValue(current, out var l) ? l : bySession[current] = []).Add((start, end));
            }
            current = null;
        }
        foreach (var line in blame.Lines)
        {
            if (line.Origin is { } o)
            {
                if (current != o.Session)
                {
                    Close();
                    current = o.Session;
                    start = line.Number;
                }
                end = line.Number;
            }
            else if (line.Trivial && current is not null)
            {
                end = line.Number;
            }
            else
            {
                Close();
            }
        }
        Close();
        return bySession.Select(kv => (kv.Key, kv.Value));
    }

    /// <summary>models.dev convention: provider/model. Unknown providers are left out rather than guessed.</summary>
    private static string? ModelId(string? model) => model switch
    {
        null or "" => null,
        _ when model.Contains('/') => model,
        _ when model.StartsWith("claude", StringComparison.OrdinalIgnoreCase) => "anthropic/" + model,
        _ when model.StartsWith("gpt", StringComparison.OrdinalIgnoreCase) || model.StartsWith("o3", StringComparison.Ordinal) || model.StartsWith("o4", StringComparison.Ordinal) => "openai/" + model,
        _ when model.StartsWith("gemini", StringComparison.OrdinalIgnoreCase) => "google/" + model,
        _ => null,
    } is { Length: <= 250 } id ? id : null;
}
