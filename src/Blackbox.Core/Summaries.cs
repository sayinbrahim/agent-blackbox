using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Blackbox.Core;

/// <summary>
/// Evidence summaries: .blackbox/summaries/&lt;session&gt;.json, small and prompt-free, so a team can commit them while the raw logs
/// stay local. They are what <c>bbx check</c> reads in CI. A summary can't be verified without its raw log
/// (<see cref="Verify"/>); a signature (<see cref="SummarySigning"/>) shows who vouches for it and that it wasn't edited since.
/// </summary>
public static class Summaries
{
    public const string DirName = "summaries";
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public static JsonObject Build(SessionLog s, BlackboxConfig config)
    {
        var rx = RequirementExtractor.Lenient(config);
        var redactor = new Redactor(config.ExtraPatterns, Redactor.PersonalLiterals());
        var classifier = new CommandClassifier(config);
        var sources = config.RequirementSources;
        var start = s.StartRecord;

        // IDs a prompt carries: stored at record time (0.4+), else read from the prompt text.
        IReadOnlyList<string> PromptIds(JsonObject p) =>
            !sources.Contains("prompt") ? []
            : p.O("data")?["requirement_ids"] is JsonArray a ? [.. a.Select(n => n!.GetValue<string>())]
            : rx.Find(p.O("data").S("prompt"));

        var branchIds = sources.Contains("branch") ? rx.Find(s.Branch) : [];
        var sessionIds = new SortedSet<string>(branchIds, StringComparer.Ordinal);
        foreach (var p in s.Prompts)
        {
            sessionIds.UnionWith(PromptIds(p));
        }

        var files = new JsonArray();
        foreach (var g in s.Records.Where(r => r.IsFileChange() && r.O("data").B("success") != false && r.O("data").S("file") is { } f && !f.StartsWith("<outside>", StringComparison.Ordinal) && !config.IsIgnored(f))
                     .GroupBy(r => r.O("data").S("file")!, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            // A file traces to every prompt up to its edits: a follow-up ("now fix the test") continues the requirement.
            var ids = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var edit in g)
            {
                var prompt = s.PromptOf(edit);
                foreach (var p in s.Prompts.Where(p => prompt is not null && p.Seq() <= prompt.Seq()))
                {
                    ids.UnionWith(PromptIds(p));
                }
            }
            files.Add((JsonNode)new JsonObject
            {
                ["path"] = g.Key,
                ["before_hash"] = g.First().O("data").S("before_hash"),
                ["after_hash"] = g.Last().O("data").S("after_hash"),
                ["edits"] = g.Count(),
                ["last_edit"] = g.Last().S("ts"),
                ["requirement_ids"] = Array(ids),
            });
        }

        var tests = new JsonArray();
        foreach (var r in s.Records.Where(r => r.Kind() == "TestCompleted"))
        {
            var d = r.O("data");
            var counts = SessionAnalysis.ParseTestCounts(d.S("output_tail") ?? d.S("error"));
            var command = d.O("input").S("command") ?? "";
            if (classifier.TestCommand(command) is not { } call)
            {
                continue; // an older log's misread command (e.g. a heredoc that mentions "dotnet test"): not a test run, and its text stays out
            }
            tests.Add((JsonNode)new JsonObject
            {
                ["command"] = redactor.Redact(call), // the test call only, not the whole shell line
                ["ts"] = r.S("ts"),
                ["success"] = d?["success"]?.DeepClone(),
                ["exit_code"] = d?["exit_code"]?.DeepClone(),
                ["counts"] = counts is null ? null : new JsonObject { ["p"] = counts.Passed, ["f"] = counts.Failed, ["s"] = counts.Skipped, ["t"] = counts.Total },
                ["partial"] = FreshnessTracker.IsFiltered(command),
            });
        }

        var freshness = SessionAnalysis.ComputeFreshness(s.Records, config);
        return new JsonObject
        {
            ["schema"] = 1,
            ["session"] = s.Id,
            ["agent"] = start.O("data").S("agent") ?? AgentAdapter.ClaudeCode,
            ["start"] = s.Records.Count > 0 ? s.Records[0].S("ts") : null,
            ["end"] = s.Records.Count > 0 ? s.Records[^1].S("ts") : null,
            ["branch"] = s.Branch,
            ["head_commit"] = s.Head,
            ["requirement_ids"] = Array(sessionIds),
            ["prompts"] = s.Prompts.Count(),
            ["files"] = files,
            ["tests"] = tests,
            ["verification"] = freshness.Label,
            ["guard"] = new JsonObject
            {
                ["blocks"] = s.Records.Count(r => r.Kind() == "GuardBlocked"),
                ["warned"] = s.Records.Count(r => r.Kind() == "GuardWarned"),
                ["gave_up"] = s.Records.Any(r => r.Kind() == "GuardGaveUp"),
            },
            ["chain"] = new JsonObject { ["records"] = s.Records.Count, ["head"] = s.Records.Count > 0 ? s.Records[^1].S("hash") : null },
        };
    }

    /// <summary>Null when the summary matches its log: its chain head is the log's record at that position (the log may have grown since).</summary>
    public static string? Verify(JsonObject summary, SessionLog log)
    {
        var n = summary.O("chain").I("records") ?? -1;
        var head = summary.O("chain").S("head");
        if (n < 1 || n > log.Records.Count)
        {
            return $"summary covers {n} records but the log has {log.Records.Count}";
        }
        return log.Records[n - 1].S("hash") == head ? null : $"summary chain head does not match record #{n - 1} of the log";
    }

    public static string PathFor(string root, string session) =>
        Path.Combine(root, HookRecorder.DirName, DirName, SessionStore.SafeId(session) + ".json");

    public static string Write(string root, SessionLog s, BlackboxConfig config, ECDsa? key = null)
    {
        var path = PathFor(root, s.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        var summary = Build(s, config);
        if (key is not null)
        {
            SummarySigning.Sign(summary, key);
        }
        File.WriteAllText(tmp, summary.ToJsonString() + "\n", Utf8NoBom);
        File.Move(tmp, path, overwrite: true);
        return path;
    }

    public static IReadOnlyList<string> WriteAll(string root, BlackboxConfig config) =>
        [.. SessionLog.LoadAll(root).Where(s => s.Records.Count > 0).Select(s => Write(root, s, config))];

    public static IReadOnlyList<JsonObject> Load(string root)
    {
        var dir = Path.Combine(root, HookRecorder.DirName, DirName);
        return Directory.Exists(dir)
            ? [.. Directory.GetFiles(dir, "*.json").Order(StringComparer.Ordinal).Select(f => JsonNode.Parse(File.ReadAllText(f)) as JsonObject).OfType<JsonObject>()]
            : [];
    }

    private static JsonArray Array(IEnumerable<string> items) => new([.. items.Select(i => (JsonNode)i)]);
}
