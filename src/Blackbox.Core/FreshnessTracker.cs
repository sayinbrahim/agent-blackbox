using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Blackbox.Core;

/// <summary>
/// Verification freshness, folded one record at a time, so the Stop gate can keep it in a small state file instead of
/// rereading the session. Keeps only what the verdict needs: the last counted test run, the first source change after it,
/// guard blocks and test files edited since the last pass.
/// </summary>
public sealed partial class FreshnessTracker(BlackboxConfig config)
{
    /// <summary>The last test run that counts (null when none). Slim copy: ts, seq, command, success, counts, partial.</summary>
    public JsonObject? LastTest { get; private set; }

    /// <summary>A passing run that executed fewer than verification.min_tests tests, after LastTest. It does not count.</summary>
    public JsonObject? IgnoredRun { get; private set; }

    /// <summary>The first source change after LastTest. Slim copy: ts, seq, file.</summary>
    public JsonObject? ChangeAfterTest { get; private set; }

    public bool AnySourceChange { get; private set; }

    public bool TestCommandSeen { get; private set; }

    /// <summary>Stop-gate blocks since the last passing test run (or the session start).</summary>
    public int BlocksSincePass { get; private set; }

    public List<string> TestFilesSincePass { get; } = [];

    public int Seq { get; private set; } = -1;

    public string? Hash { get; private set; }

    public void Add(JsonObject r)
    {
        Seq = r.Seq();
        Hash = r.S("hash");
        var d = r.O("data");
        switch (r.Kind())
        {
            case "TestCompleted":
            {
                TestCommandSeen = true;
                var command = d.O("input").S("command") ?? "";
                var counts = SessionAnalysis.ParseTestCounts(d.S("output_tail") ?? d.S("error"));
                var run = new JsonObject
                {
                    ["ts"] = r.S("ts"),
                    ["seq"] = r.Seq(),
                    ["command"] = command,
                    ["success"] = d?["success"]?.DeepClone(),
                    ["counts"] = counts is null ? null : new JsonObject { ["p"] = counts.Passed, ["f"] = counts.Failed, ["s"] = counts.Skipped, ["t"] = counts.Total },
                    ["partial"] = Filtered().IsMatch(command),
                };
                if (d.B("success") == true && counts is not null && counts.Total < config.MinTests)
                {
                    IgnoredRun = run; // "dotnet test --filter Nope" passes with 0 tests: not evidence
                    return;
                }
                LastTest = run;
                IgnoredRun = null;
                ChangeAfterTest = null;
                if (d.B("success") == true)
                {
                    BlocksSincePass = 0;
                    TestFilesSincePass.Clear();
                }
                return;
            }
            case "GuardBlocked":
                BlocksSincePass++;
                return;
        }
        if (IsSourceChange(r, config))
        {
            AnySourceChange = true;
            var file = d.S("file") ?? "?";
            ChangeAfterTest ??= LastTest is null ? null : new JsonObject { ["ts"] = r.S("ts"), ["seq"] = r.Seq(), ["file"] = file };
            if (Checker.IsTestPath(file) && !TestFilesSincePass.Contains(file))
            {
                TestFilesSincePass.Add(file);
            }
        }
    }

    public static bool IsSourceChange(JsonObject r, BlackboxConfig config) =>
        r.Kind() is "FileCreated" or "FileModified" or "FileDeleted"
        && r.O("data").B("success") != false
        && config.IsSource(r.O("data").S("file"));

    public Freshness Freshness(BlackboxConfig config)
    {
        var clock = SessionAnalysis.Clock;
        var zero = IgnoredRun is null ? "" : $" The test run at {clock(IgnoredRun)} executed {IgnoredRun.O("counts").I("t") ?? 0} tests and does not count.";
        if (LastTest is null)
        {
            return new(VerificationState.Unverified, null, null, (AnySourceChange
                ? "Source changed but no test run was recorded. Verification is UNVERIFIED."
                : "No source changes and no test runs recorded. Verification is UNVERIFIED.") + zero);
        }
        if (LastTest["success"] is null)
        {
            return new(VerificationState.Unverified, LastTest, ChangeAfterTest,
                $"A test command ran at {clock(LastTest)}, but its result was not recorded (this agent's hooks don't report exit codes). Verification is UNVERIFIED.");
        }
        if (LastTest.B("success") != true)
        {
            return new(VerificationState.Failed, LastTest, ChangeAfterTest, $"Last test run at {clock(LastTest)} failed. Verification is FAILED.");
        }
        if (ChangeAfterTest is not null)
        {
            return new(VerificationState.Stale, LastTest, ChangeAfterTest,
                $"Source changed at {clock(ChangeAfterTest)} after last passing test at {clock(LastTest)}. Verification is STALE.{zero}");
        }
        if (LastTest.B("partial") == true && config.FilteredRuns != "full")
        {
            return new(VerificationState.Partial, LastTest, null,
                $"Tests passed at {clock(LastTest)}, after the last source change, but only a filtered run (`{SessionAnalysis.OneLine(LastTest.S("command") ?? "", 80)}`). Verification is PARTIAL.");
        }
        return new(VerificationState.Verified, LastTest, null,
            $"Tests passed at {clock(LastTest)}, after the last source change. This shows the tests passed, not that the code is correct.");
    }

    public JsonObject ToJson() => new()
    {
        ["schema"] = 1,
        ["seq"] = Seq,
        ["hash"] = Hash,
        ["last_test"] = LastTest?.DeepClone(),
        ["ignored_run"] = IgnoredRun?.DeepClone(),
        ["change_after_test"] = ChangeAfterTest?.DeepClone(),
        ["any_source_change"] = AnySourceChange,
        ["test_command_seen"] = TestCommandSeen,
        ["blocks_since_pass"] = BlocksSincePass,
        ["test_files_since_pass"] = new JsonArray([.. TestFilesSincePass.Select(f => (JsonNode)f)]),
    };

    public static FreshnessTracker FromJson(JsonObject o, BlackboxConfig config)
    {
        if (o.I("schema") != 1)
        {
            throw new InvalidDataException("unknown state schema");
        }
        var t = new FreshnessTracker(config)
        {
            Seq = o.I("seq") ?? -1,
            Hash = o.S("hash"),
            LastTest = o.O("last_test")?.DeepClone().AsObject(),
            IgnoredRun = o.O("ignored_run")?.DeepClone().AsObject(),
            ChangeAfterTest = o.O("change_after_test")?.DeepClone().AsObject(),
            AnySourceChange = o.B("any_source_change") == true,
            TestCommandSeen = o.B("test_command_seen") == true,
            BlocksSincePass = o.I("blocks_since_pass") ?? 0,
        };
        t.TestFilesSincePass.AddRange((o["test_files_since_pass"] as JsonArray ?? []).Select(n => n!.GetValue<string>()));
        return t;
    }

    public static bool IsFiltered(string command) => Filtered().IsMatch(command);

    // --filter (dotnet), -k (pytest), -t / --testNamePattern (jest), -run (go): a run of selected tests only.
    [GeneratedRegex(@"(?:^|\s)(?:--filter|-k|-t|--testNamePattern|-run)(?:[\s=]|$)")]
    private static partial Regex Filtered();
}

/// <summary>
/// .blackbox/state/&lt;session&gt;.json: a cache of FreshnessTracker, not evidence. It is outside the hash chain and is rebuilt
/// from the session log whenever it is missing, unreadable or does not end at the log's last record.
/// </summary>
public static class GateState
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public static string PathFor(string blackboxDir, string session) =>
        System.IO.Path.Combine(blackboxDir, "state", SessionStore.SafeId(session) + ".json");

    /// <summary>The tracker for a session, from the cache when it matches the log's last record, else rebuilt from the log.</summary>
    public static FreshnessTracker Load(string blackboxDir, string session, BlackboxConfig config)
    {
        var log = new SessionStore(blackboxDir).FindSessionFile(session) ?? throw new InvalidOperationException($"No session log for {session}.");
        var last = SessionStore.ReadLastLine(log) is { } line ? JsonNode.Parse(line) as JsonObject : null;
        var cached = TryRead(blackboxDir, session, config);
        if (cached is not null && last is not null && cached.Seq == last.Seq() && cached.Hash == last.S("hash"))
        {
            return cached;
        }
        var t = Rebuild(log, config);
        Save(blackboxDir, session, t);
        return t;
    }

    /// <summary>Called inside the store lock after each append: one step when the cache ends at the previous record, else a rebuild.</summary>
    public static void Update(string blackboxDir, string sessionFile, JsonObject appended, BlackboxConfig config)
    {
        var session = appended.S("session") ?? "unknown";
        var t = TryRead(blackboxDir, session, config);
        if (t is not null && t.Seq == appended.Seq() - 1 && t.Hash == appended.S("prev"))
        {
            t.Add(appended);
        }
        else
        {
            t = Rebuild(sessionFile, config);
        }
        Save(blackboxDir, session, t);
    }

    private static FreshnessTracker Rebuild(string log, BlackboxConfig config)
    {
        var t = new FreshnessTracker(config);
        foreach (var line in File.ReadLines(log).Where(l => l.Length > 0))
        {
            t.Add(JsonNode.Parse(line)!.AsObject());
        }
        return t;
    }

    private static FreshnessTracker? TryRead(string blackboxDir, string session, BlackboxConfig config)
    {
        try
        {
            var path = PathFor(blackboxDir, session);
            return File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject o ? FreshnessTracker.FromJson(o, config) : null;
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidDataException or InvalidOperationException or IOException or FormatException)
        {
            return null; // a broken cache is rebuilt, never trusted
        }
    }

    private static void Save(string blackboxDir, string session, FreshnessTracker t)
    {
        var path = PathFor(blackboxDir, session);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, t.ToJson().ToJsonString(), Utf8NoBom);
        File.Move(tmp, path, overwrite: true);
    }
}
