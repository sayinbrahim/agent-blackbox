using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Blackbox.Core;

/// <param name="Base">Changes since the merge base with this ref. Null: every recorded session.</param>
/// <param name="LegacyTrace">0.2-0.3 --require-trace: sets the requirement pattern and makes the rule fail.</param>
/// <param name="LegacyTests">0.2-0.3 --require-tests: makes the tests rule fail.</param>
public sealed record CheckOptions(string? Base, string Head = "HEAD", string? LegacyTrace = null, bool LegacyTests = false);

/// <param name="Level">warn or fail.</param>
public sealed record CheckFinding(string Rule, string Level, string? File, string? Session, string Message);

/// <param name="Match">exact (a session's last edit is the committed content), likely (edited by a session since the base) or none.</param>
public sealed record CheckFileResult(string Path, string Match, IReadOnlyList<string> Sessions, IReadOnlyList<string> RequirementIds);

public sealed record CheckReport(
    string Evidence, string? Base, string Head, string? MergeBase, IReadOnlyDictionary<string, string> Rules,
    IReadOnlyList<CheckFinding> Findings, IReadOnlyList<CheckFileResult> Files, IReadOnlyList<JsonObject> Sessions)
{
    public bool Passed => Findings.All(f => f.Level != "fail");

    /// <summary>Machine output, schema 1. Keep fields stable; add, don't rename.</summary>
    public JsonObject ToJson() => new()
    {
        ["schema"] = 1,
        ["passed"] = Passed,
        ["evidence"] = Evidence,
        ["base"] = Base,
        ["head"] = Head,
        ["merge_base"] = MergeBase,
        ["rules"] = new JsonObject([.. Rules.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value))]),
        ["findings"] = new JsonArray([.. Findings.Select(f => (JsonNode)new JsonObject
        {
            ["rule"] = f.Rule, ["level"] = f.Level, ["file"] = f.File, ["session"] = f.Session, ["message"] = f.Message,
        })]),
        ["files"] = new JsonArray([.. Files.Select(f => (JsonNode)new JsonObject
        {
            ["path"] = f.Path, ["match"] = f.Match,
            ["sessions"] = new JsonArray([.. f.Sessions.Select(x => (JsonNode)x)]),
            ["requirement_ids"] = new JsonArray([.. f.RequirementIds.Select(x => (JsonNode)x)]),
        })]),
        ["sessions"] = new JsonArray([.. Sessions.Select(s => (JsonNode)new JsonObject
        {
            ["id"] = s.S("session"), ["start"] = s.S("start"), ["end"] = s.S("end"), ["branch"] = s.S("branch"),
            ["verification"] = s.S("verification"), ["requirement_ids"] = s["requirement_ids"]?.DeepClone(),
            ["prompts"] = s.I("prompts"), ["guard_blocks"] = s.O("guard").I("blocks") ?? 0,
            ["files"] = new JsonArray([.. (s["files"] as JsonArray ?? []).Select(f => (JsonNode)f!.S("path")!)]),
        })]),
    };
}

/// <summary>
/// <c>bbx check</c>: rules over evidence summaries (built from raw logs where they exist, read from .blackbox/summaries where not).
/// fresh: a session behind the change ended STALE or FAILED. requirement: no ID in the prompts behind a file, the session's branch
/// or the commits that changed it. tests: no passing test run after the session's last edit of a source file. unrecorded: a changed
/// source file no recorded session explains. signature: no summary signed by a trusted key. Integrity problems (broken chain, summary that disagrees with its log or was edited after signing) always fail.
/// </summary>
public static partial class Checker
{
    public static readonly string[] RuleNames = ["fresh", "requirement", "tests", "unrecorded", "signature"];

    public static Dictionary<string, string> Rules(BlackboxConfig config, string? legacyTrace = null, bool legacyTests = false)
    {
        var rules = RuleNames.ToDictionary(r => r, r => config.CheckRules.GetValueOrDefault(r) is { } v && v is "off" or "warn" or "fail" ? v : Default(r));
        if (legacyTrace is not null)
        {
            rules["requirement"] = "fail";
        }
        if (legacyTests)
        {
            rules["tests"] = "fail";
        }
        return rules;

        static string Default(string rule) => rule switch { "fresh" => "fail", "unrecorded" or "signature" => "off", _ => "warn" };
    }

    public static RequirementExtractor Extractor(BlackboxConfig config, string? legacyTrace = null) =>
        legacyTrace is null ? RequirementExtractor.From(config) : RequirementExtractor.From(legacyTrace);

    public static CheckReport Run(string root, BlackboxConfig config, CheckOptions options)
    {
        var rules = Rules(config, options.LegacyTrace, options.LegacyTests);
        var rx = Extractor(config, options.LegacyTrace);
        if (options.LegacyTrace is not null)
        {
            config = config.WithRequirementPattern(options.LegacyTrace);
        }
        var findings = new List<CheckFinding>();

        // Evidence: raw logs where present (and committed summaries checked against them), committed summaries elsewhere.
        var logs = SessionLog.LoadAll(root);
        var byId = logs.ToDictionary(l => SessionStore.SafeId(l.Id), StringComparer.Ordinal);
        var summaries = new List<JsonObject>();
        foreach (var log in logs.Where(l => l.Records.Count > 0))
        {
            if (!log.Verify.Ok)
            {
                findings.Add(new("integrity", "fail", null, log.ShortId, $"Session {log.ShortId}: hash chain verification failed ({log.Verify.Error})."));
            }
            summaries.Add(Summaries.Build(log, config));
        }
        var committed = Summaries.Load(root);
        foreach (var s in committed)
        {
            var id = SessionStore.SafeId(s.S("session"));
            if (byId.TryGetValue(id, out var log))
            {
                if (Summaries.Verify(s, log) is { } problem)
                {
                    findings.Add(new("integrity", "fail", null, Short(id), $"Summary {Short(id)} disagrees with its session log: {problem}."));
                }
            }
            else
            {
                summaries.Add(s);
            }
        }
        var summaryOnly = committed.Count(s => !byId.ContainsKey(SessionStore.SafeId(s.S("session"))));
        var evidence = (logs.Count > 0, summaryOnly > 0) switch
        {
            (true, true) => "mixed",
            (true, false) => "raw",
            (false, true) => "summaries",
            _ => "none",
        };

        // Scope: files changed in base..head and the sessions that explain them; without a base, every session.
        string? mergeBase = null;
        DateTimeOffset? baseTime = null;
        List<string> changed;
        if (options.Base is not null)
        {
            mergeBase = Investigator.Git(root, "merge-base", options.Base, options.Head).Trim();
            baseTime = DateTimeOffset.FromUnixTimeSeconds(long.Parse(Investigator.Git(root, "show", "-s", "--format=%ct", mergeBase).Trim(), CultureInfo.InvariantCulture));
            changed = [.. Investigator.Git(root, "diff", "--name-only", "--no-renames", mergeBase, options.Head)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(f => !f.StartsWith(HookRecorder.DirName + "/", StringComparison.Ordinal) && !config.IsIgnored(f))];
        }
        else
        {
            changed = [.. summaries.SelectMany(Files).Select(f => f.S("path")!).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        }

        var files = new List<CheckFileResult>();
        var inScope = new List<JsonObject>(options.Base is null ? summaries : []);
        foreach (var path in changed)
        {
            var edits = summaries.Select(s => (Summary: s, File: Files(s).FirstOrDefault(f => f.S("path") == path))).Where(x => x.File is not null).ToList();
            var committedHashes = Investigator.BlobHashes(root, options.Head, path);
            var exact = edits.Where(e => e.File!.S("after_hash") is { } h && committedHashes.Contains(h)).ToList();
            var likely = edits.Where(e => baseTime is null || (DateTimeOffset.TryParse(e.Summary.S("end"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var end) && end >= baseTime)).ToList();
            // Several sessions can have written the same content; the last one is behind the committed change.
            var (match, behind) = exact.Count > 0 ? ("exact", [exact.MaxBy(e => e.Summary.S("end"), StringComparer.Ordinal)]) : likely.Count > 0 ? ("likely", likely) : ("none", []);
            foreach (var b in behind.Where(b => !inScope.Contains(b.Summary)))
            {
                inScope.Add(b.Summary);
            }

            var ids = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var (s, f) in behind)
            {
                ids.UnionWith(Strings(f!["requirement_ids"]));
                if (config.RequirementSources.Contains("branch"))
                {
                    ids.UnionWith(rx.Find(s.S("branch")));
                }
            }
            if (mergeBase is not null && config.RequirementSources.Contains("commit") && behind.Count > 0)
            {
                ids.UnionWith(rx.Find(Investigator.Git(root, "log", "--format=%B", $"{mergeBase}..{options.Head}", "--", path)));
            }
            files.Add(new(path, match, [.. behind.Select(b => b.Summary.S("session")!).Distinct()], [.. ids]));

            var source = config.IsSource(path) && !IsTestPath(config, path);
            if (behind.Count == 0)
            {
                if (source && options.Base is not null)
                {
                    Add("unrecorded", path, null, $"{path}: changed with no recorded agent edit (human-written or unrecorded).");
                }
                continue;
            }
            if (!config.IsSource(path))
            {
                continue;
            }
            if (ids.Count == 0)
            {
                Add("requirement", path, Short(behind[0].Summary.S("session")), $"{path}: no requirement ID in the prompts behind it, the branch or the commits.");
            }
            if (source)
            {
                foreach (var (s, f) in behind.Where(b => !HasPassingRunAfter(b.Summary, b.File!.S("last_edit"), config)))
                {
                    Add("tests", path, Short(s.S("session")), $"{path}: changed by session {Short(s.S("session"))} with no passing test run afterwards.");
                }
            }
        }

        foreach (var s in inScope.Where(s => s.S("verification") is "STALE" or "FAILED"))
        {
            Add("fresh", null, Short(s.S("session")), $"Session {Short(s.S("session"))} ended {s.S("verification")}: {(s.S("verification") == "STALE" ? "source changed after the last passing test run" : "the last test run failed")}.");
        }

        // Summaries used without their raw log, and raw logs that came in with the change: their chain can be recomputed by anyone,
        // so a committed log needs a signed summary that covers all of it. A developer's own uncommitted log needs none.
        var committedLogs = options.Base is null || rules["signature"] == "off" ? [] : Investigator
            .Git(root, "ls-tree", "-r", "--name-only", options.Head, "--", $"{HookRecorder.DirName}/sessions/")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(f => Path.GetFileName(f)).ToHashSet(StringComparer.Ordinal);
        IReadOnlyDictionary<string, string>? trusted = null;
        foreach (var s in inScope)
        {
            var sessionId = SessionStore.SafeId(s.S("session"));
            var id = Short(sessionId);
            var log = byId.GetValueOrDefault(sessionId);
            if (log is not null && !committedLogs.Contains(Path.GetFileName(log.File)))
            {
                continue;
            }
            var summary = log is null ? s : committed.FirstOrDefault(c => SessionStore.SafeId(c.S("session")) == sessionId);
            var signature = summary is null ? new("unsigned") : SummarySigning.Check(summary, trusted ??= SummarySigning.TrustedKeys(root, mergeBase));
            if (signature.State == "invalid")
            {
                findings.Add(new("integrity", "fail", null, id, $"Summary {id} was changed after {signature.Signer} signed it."));
            }
            else if (signature.State == "unknown")
            {
                Add("signature", null, id, $"Summary {id} is signed by a key that is not trusted{(mergeBase is null ? "" : " on the base branch")}.");
            }
            else if (signature.State == "unsigned")
            {
                Add("signature", null, id, $"Session {id} has no signed summary ('bbx keygen' sets up signing).");
            }
            else if (log is not null && summary.O("chain").I("records") != log.Records.Count)
            {
                Add("signature", null, id, $"Session {id}: the committed log has records its signed summary does not cover ('bbx summarize' signs it again).");
            }
        }

        var order = new[] { "integrity", "fresh", "requirement", "tests", "unrecorded", "signature" };
        return new(evidence, options.Base, options.Head, mergeBase, rules,
            [.. findings.OrderBy(f => System.Array.IndexOf(order, f.Rule)).ThenBy(f => f.File, StringComparer.Ordinal)],
            files, [.. inScope.OrderBy(s => s.S("start"), StringComparer.Ordinal)]);

        void Add(string rule, string? file, string? session, string message)
        {
            if (rules[rule] != "off")
            {
                findings.Add(new(rule, rules[rule], file, session, message));
            }
        }
    }

    /// <summary>A passing run after the edit that ran at least min_tests tests (when the count is known). A touched test file is not enough.</summary>
    private static bool HasPassingRunAfter(JsonObject summary, string? lastEdit, BlackboxConfig config) =>
        (summary["tests"] as JsonArray ?? []).OfType<JsonObject>().Any(t =>
            t.B("success") == true
            && (t.O("counts").I("t") is not { } n || n >= config.MinTests)
            && string.CompareOrdinal(t.S("ts"), lastEdit) > 0);

    private static IEnumerable<JsonObject> Files(JsonObject summary) => (summary["files"] as JsonArray ?? []).OfType<JsonObject>();

    private static IEnumerable<string> Strings(JsonNode? n) => (n as JsonArray ?? []).Select(x => x!.GetValue<string>());

    private static string Short(string? id) => id is { Length: > 8 } ? id[..8] : id ?? "?";

    /// <summary>Test files: check.test_paths globs, or by convention a tests/spec segment or a name ending in Test(s)/Spec.</summary>
    public static bool IsTestPath(BlackboxConfig config, string path) => config.IsTestPath(path) || IsTestPath(path);

    public static bool IsTestPath(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        return TestSegment().IsMatch(path)
            || name.EndsWith("Test", StringComparison.Ordinal) || name.EndsWith("Tests", StringComparison.Ordinal)
            || name.EndsWith("Spec", StringComparison.Ordinal);
    }

    [GeneratedRegex(@"(^|[/\\._-])(tests?|specs?|__tests__)([/\\._-]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex TestSegment();
}
