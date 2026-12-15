using System.Globalization;
using System.Net;
using System.Text;
using Blackbox.Core;

namespace Blackbox.Report;

/// <summary>index.html of a bbx audit package: one page an auditor can read without bbx.</summary>
public static class AuditHtml
{
    public static string Render(AuditReport r, string bbxVersion, DateTimeOffset now, IReadOnlyList<string> packageFiles)
    {
        var c = r.Check;
        var head = r.HeadCommit is { Length: >= 10 } h ? h[..10] : c.Head;
        var headline = !r.IntegrityOk ? "Integrity check failed: recorded logs were altered"
            : !c.Passed ? "Findings require review"
            : "Evidence recorded for this change";
        var sb = new StringBuilder(HtmlReport.Head($"bbx audit · {head}"));
        sb.Append("<main><header class=\"placard\"><div><div class=\"kicker\">agent-blackbox · audit evidence package</div>");
        sb.Append($"<h1>{E(headline)}</h1></div><div class=\"id\">commit {E(head)}<br>{E(c.Base is null ? "scope: every recorded session" : $"scope: {c.Base}..{c.Head}")}<br>generated {E(Fmt.When(now))}</div></header>");

        sb.Append("<h2>Summary</h2><div class=\"grid\">");
        var ai = r.Attribution.Sum(f => f.AiLines);
        var counted = ai + r.Attribution.Sum(f => f.HumanLines);
        Tile(sb, "Check", c.Passed ? "PASSED" : "FAILED");
        Tile(sb, "Requirements", N(r.Rtm.Rows.Count));
        Tile(sb, "Sessions", N(c.Sessions.Count));
        Tile(sb, "Files changed", N(c.Files.Count));
        Tile(sb, "AI-written lines", counted == 0 ? "—" : $"{ai}/{counted} ({(int)Math.Round(100.0 * ai / counted)}%)");
        Tile(sb, "Hash chains", r.Chains.Count == 0 ? "—" : $"{r.Chains.Count(x => x.Ok)}/{r.Chains.Count} intact");
        sb.Append("</div><div class=\"status\">");
        sb.Append($"<span class=\"badge {(c.Passed ? "ok" : "bad")}\">CHECK {(c.Passed ? "PASSED" : "FAILED")}</span>");
        sb.Append($"<span class=\"badge {(r.IntegrityOk ? "ok" : "bad")}\">INTEGRITY {(r.IntegrityOk ? "OK" : "BROKEN")}</span>");
        sb.Append($"<span class=\"badge {(r.Rtm.Unlinked.Count == 0 ? "ok" : "warn")}\">{N(r.Rtm.Unlinked.Count)} AI CHANGE(S) WITHOUT A REQUIREMENT</span></div>");
        sb.Append($"<p class=\"msg\">{E(Audit.Note)}</p>");
        sb.Append($"<p class=\"msg\">Evidence: {E(c.Evidence switch { "raw" => "raw session logs on this machine", "summaries" => "committed evidence summaries (no raw logs here: no line attribution, no chain check)", "mixed" => "raw session logs and committed summaries", _ => "none recorded" })}.</p>");

        sb.Append("<h2>Findings</h2>");
        if (c.Findings.Count == 0)
        {
            sb.Append("<p class=\"empty\">No findings.</p>");
        }
        else
        {
            Table(sb, ["Level", "Rule", "File", "Session", "Finding"], c.Findings.Select(f => new[]
            {
                Badge(f.Level == "fail" ? "bad" : "warn", f.Level.ToUpperInvariant()), E(f.Rule), Code(f.File), Code(f.Session), E(f.Message),
            }), wrap: [4]);
        }

        sb.Append("<h2>Requirements traceability</h2>");
        sb.Append($"<p class=\"msg\">{E(Rtm.Note)}</p>");
        if (r.Rtm.Rows.Count == 0)
        {
            sb.Append("<p class=\"empty\">No requirement IDs found in the prompts, branches or commits behind these changes.</p>");
        }
        else
        {
            Table(sb, ["Requirement", "Status", "Test evidence", "Files", "Sessions", "Commits"], r.Rtm.Rows.Select(row => new[]
            {
                E(row.Requirement), Badge(Cls(row.Status), row.Status), E(row.TestEvidence), Codes(row.Files), Codes(row.Sessions.Select(Short)), Codes(row.Commits),
            }), wrap: [2, 3]);
        }
        if (r.Rtm.Unlinked.Count > 0)
        {
            sb.Append("<h2>AI changes without a requirement</h2>");
            Table(sb, ["File", "Sessions"], r.Rtm.Unlinked.Select(u => new[] { Code(u.File), Codes(u.Sessions.Select(Short)) }));
        }

        sb.Append("<h2>Who wrote the changed lines</h2>");
        if (r.Attribution.Count == 0)
        {
            sb.Append("<p class=\"empty\">No raw session logs on this machine, so lines can't be attributed. Run bbx audit where the sessions were recorded.</p>");
        }
        else
        {
            Table(sb, ["File", "AI lines", "Human lines", "AI share", "Note"], r.Attribution.Select(f => new[]
            {
                Code(f.Path), N(f.AiLines), N(f.HumanLines), f.AiLines + f.HumanLines == 0 ? "—" : $"{(int)Math.Round(100.0 * f.AiLines / (f.AiLines + f.HumanLines))}%", E(f.Note ?? ""),
            }), numeric: [1, 2, 3], wrap: [4]);
            sb.Append("<p class=\"msg\">Lines whose hash matches a line a recorded agent edit added count as AI; the rest count as human. Blank lines and lone braces are not counted.</p>");
        }

        sb.Append("<h2>Integrity</h2>");
        if (r.Chains.Count == 0)
        {
            sb.Append("<p class=\"empty\">No raw session logs on this machine to verify.</p>");
        }
        else
        {
            Table(sb, ["Session", "Records", "Hash chain"], r.Chains.Select(x => new[]
            {
                Code(Short(x.Session ?? Path.GetFileNameWithoutExtension(x.File))), N(x.Records), x.Ok ? Badge("ok", "INTACT") : Badge("bad", "BROKEN") + " " + E(x.Error ?? ""),
            }), numeric: [1]);
        }
        sb.Append(r.Anchors.Count == 0
            ? "<p class=\"msg\">No chain heads anchored in git commits ('bbx anchor --install-hook' adds them), so a log rewritten together with its whole chain would not be detected.</p>"
            : $"<p class=\"msg\">{N(r.Anchors.Count(a => a.Problem is null))} of {N(r.Anchors.Count)} chain head(s) anchored in git commits match the logs.</p>");
        foreach (var a in r.Anchors.Where(a => a.Problem is not null))
        {
            sb.Append($"<p class=\"msg\">{Badge("bad", "ANCHOR")} commit {Code(a.Commit[..Math.Min(10, a.Commit.Length)])}, session {Code(Short(a.Anchor.Session))}: {E(a.Problem!)}</p>");
        }

        sb.Append("<h2>Package</h2><p class=\"msg\">");
        sb.Append(string.Join(", ", packageFiles.Select(Code)));
        sb.Append(". Check that nothing was changed after it was generated: <code>sha256sum -c SHA256SUMS</code>.</p>");
        sb.Append($"<footer>Generated by agent-blackbox v{E(bbxVersion)} on {E(Fmt.When(now))}{(r.HeadCommit is null ? "" : $" for commit <code>{E(r.HeadCommit)}</code>")}<br>{E(Fmt.Limits)}</footer>");
        sb.Append("</main></body></html>\n");
        return sb.ToString();
    }

    private static void Tile(StringBuilder sb, string k, string v) =>
        sb.Append($"<div class=\"tile\"><div class=\"k\">{E(k)}</div><div class=\"v\">{E(v)}</div></div>");

    /// <param name="rows">Cells already HTML-encoded.</param>
    private static void Table(StringBuilder sb, string[] headers, IEnumerable<string[]> rows, int[]? numeric = null, int[]? wrap = null)
    {
        sb.Append("<div class=\"tablewrap\"><table><thead><tr>");
        foreach (var h in headers)
        {
            sb.Append($"<th>{E(h)}</th>");
        }
        sb.Append("</tr></thead><tbody>");
        foreach (var row in rows)
        {
            sb.Append("<tr>");
            for (var i = 0; i < row.Length; i++)
            {
                sb.Append(numeric?.Contains(i) == true ? $"<td class=\"num\">{row[i]}</td>" : wrap?.Contains(i) == true ? $"<td class=\"wrap\">{row[i]}</td>" : $"<td>{row[i]}</td>");
            }
            sb.Append("</tr>");
        }
        sb.Append("</tbody></table></div>");
    }

    private static string Cls(string status) => status switch { "VERIFIED" or "PARTIAL" => "ok", "FAILED" => "bad", _ => "warn" };

    private static string Badge(string cls, string text) => $"<span class=\"badge {cls}\">{E(text)}</span>";

    private static string Code(string? s) => string.IsNullOrEmpty(s) ? "—" : $"<code>{E(s)}</code>";

    private static string Codes(IEnumerable<string> items) => items.Any() ? string.Join(", ", items.Select(Code)) : "—";

    private static string Short(string s) => s.Length > 8 ? s[..8] : s;

    private static string N(int n) => n.ToString(CultureInfo.InvariantCulture);

    private static string E(string s) => WebUtility.HtmlEncode(s);
}
