using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Blackbox.Core;

/// <param name="Note">Why the file has no attribution, e.g. it was deleted.</param>
public sealed record AuditFile(string Path, int AiLines, int HumanLines, string? Note);

/// <param name="HeadCommit">The full commit id of the audited head, or null outside git.</param>
/// <param name="Chains">Hash chain verification of each raw session log on this machine.</param>
/// <param name="Attribution">AI and human lines of each changed file (needs the raw logs; empty without them).</param>
public sealed record AuditReport(
    string? HeadCommit, CheckReport Check, RtmReport Rtm, IReadOnlyList<VerifyResult> Chains,
    IReadOnlyList<AnchorCheck> Anchors, IReadOnlyList<AuditFile> Attribution)
{
    public bool IntegrityOk => Chains.All(c => c.Ok) && Anchors.All(a => a.Problem is null);

    public bool Passed => Check.Passed && IntegrityOk;
}

/// <summary>
/// <c>bbx audit</c>: one evidence package for a change, built from the same parts as check, rtm, verify and blame (no second implementation).
/// </summary>
public static class Audit
{
    public const string Note = "This package collects the recorded evidence behind a change: what the agent did, which requirement IDs it links to, which tests ran, and whether the logs still match their hash chains. Hash chains are tamper-evident, not tamper-proof. It is not a certification artifact and does not show that requirements are met.";

    public static AuditReport Build(string root, BlackboxConfig config, CheckOptions options)
    {
        var check = Checker.Run(root, config, options);
        var rtm = Rtm.Build(root, config, options, check);
        var sessions = SessionLog.LoadAll(root).Where(s => s.Records.Count > 0).ToList();
        string? head;
        try
        {
            head = Investigator.Git(root, "rev-parse", "--verify", options.Head + "^{commit}").Trim();
        }
        catch (InvalidOperationException)
        {
            head = null;
        }

        var attribution = new List<AuditFile>();
        if (sessions.Count > 0)
        {
            // Every changed file, not only those check matched to a session: blame goes by line hashes, and an
            // auditor wants the human-only files listed too.
            foreach (var f in check.Files)
            {
                if (!File.Exists(Path.Combine(root, f.Path)))
                {
                    attribution.Add(new(f.Path, 0, 0, "deleted"));
                    continue;
                }
                var blame = Provenance.Blame(root, f.Path, sessions);
                attribution.Add(new(f.Path, blame.AiLines, blame.HumanLines, blame.FileNote));
            }
        }
        return new(head, check, rtm, [.. sessions.Select(s => s.Verify)], Anchors.Verify(root, sessions), attribution);
    }

    public static JsonObject Json(AuditReport r, string bbxVersion, DateTimeOffset now) => new()
    {
        ["schema"] = 1,
        ["note"] = Note,
        ["generated"] = now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
        ["bbx_version"] = bbxVersion,
        ["head_commit"] = r.HeadCommit,
        ["passed"] = r.Passed,
        ["check"] = r.Check.ToJson(),
        ["rtm"] = Rtm.Json(r.Rtm),
        ["integrity"] = new JsonObject
        {
            ["ok"] = r.IntegrityOk,
            ["chains"] = new JsonArray([.. r.Chains.Select(c => (JsonNode)new JsonObject
            {
                ["session"] = c.Session, ["records"] = c.Records, ["ok"] = c.Ok, ["error"] = c.Error,
            })]),
            ["anchors"] = new JsonArray([.. r.Anchors.Select(a => (JsonNode)new JsonObject
            {
                ["commit"] = a.Commit, ["session"] = a.Anchor.Session, ["seq"] = a.Anchor.Seq, ["ok"] = a.Problem is null, ["problem"] = a.Problem,
            })]),
        },
        ["attribution"] = new JsonArray([.. r.Attribution.Select(f => (JsonNode)new JsonObject
        {
            ["path"] = f.Path, ["ai_lines"] = f.AiLines, ["human_lines"] = f.HumanLines, ["note"] = f.Note,
        })]),
    };

    /// <summary>The <c>sha256sum</c> format ("hash, two spaces, name"), sorted by name, so <c>sha256sum -c</c> checks the package.</summary>
    public static string Sha256Sums(IEnumerable<(string Name, byte[] Bytes)> files)
    {
        var sb = new StringBuilder();
        foreach (var (name, bytes) in files.OrderBy(f => f.Name, StringComparer.Ordinal))
        {
            sb.Append(HashChain.Sha256Hex(bytes)).Append("  ").Append(name).Append('\n');
        }
        return sb.ToString();
    }
}
