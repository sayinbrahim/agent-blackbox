using System.Text.Json.Nodes;
using Blackbox.Core;
using Blackbox.Tests.Shared;

namespace Blackbox.Core.Tests;

public class RequirementTests
{
    private static readonly RequirementExtractor Default = RequirementExtractor.From(new BlackboxConfig());

    [Fact]
    public void DefaultPattern_FindsJiraAndAerospaceStyleIds()
    {
        Assert.Equal(["HLR-012", "ORD-12", "SRS-4.2.1"], Default.Find("Fix ORD-12, trace to HLR-012 and SRS-4.2.1 (also ORD-12)."));
        Assert.Empty(Default.Find("refactor the order-12 thing"));
        Assert.Empty(Default.Find(null));
    }

    [Fact]
    public void Branch_YieldsTheIdInItsName() => Assert.Equal(["ORD-12"], Default.Find("feature/ORD-12-retry"));

    [Fact]
    public void CustomPattern_AndBadPatterns()
    {
        Assert.Equal(["REQ-7"], RequirementExtractor.From(new BlackboxConfig { RequirementPattern = @"REQ-\d+" }).Find("REQ-7 and ORD-1"));
        Assert.Throws<InvalidDataException>(() => RequirementExtractor.From(new BlackboxConfig { RequirementPattern = "(" }));
        Assert.Empty(RequirementExtractor.Lenient(new BlackboxConfig { RequirementPattern = "(" }).Find("ORD-1")); // the recorder never throws
    }

    [Fact]
    public void Timeout_GivesNoIds_InsteadOfHanging()
    {
        var slow = RequirementExtractor.From(new BlackboxConfig { RequirementPattern = "(a+)+$" });
        Assert.Empty(slow.Find(new string('a', 40) + "!"));
    }

    [Fact]
    public void PromptIds_AreRecorded_EvenWhenThePromptIsNot()
    {
        using var p = new TempProject();
        Directory.CreateDirectory(p.Path(".blackbox", "sessions"));
        File.WriteAllText(p.Path(".blackbox", "config.json"), """{ "record_prompts": "hash" }""");
        var input = new JsonObject { ["session_id"] = "s1", ["cwd"] = p.Root, ["hook_event_name"] = "UserPromptSubmit", ["prompt"] = "secret plan for ORD-12" };
        HookRecorder.Record("", input.ToJsonString(), p.Root, "t", DateTimeOffset.UnixEpoch);

        var text = File.ReadAllText(Directory.GetFiles(p.Path(".blackbox", "sessions")).Single());
        Assert.DoesNotContain("secret plan", text);
        var r = SessionLog.LoadAll(p.Root).Single().Records.Single();
        Assert.Equal("ORD-12", r.O("data")!["requirement_ids"]![0]!.GetValue<string>());
    }
}

public class SummaryTests
{
    private static JsonObject Build(TempProject p, BlackboxConfig? config = null) =>
        Summaries.Build(SessionLog.LoadAll(p.Root).Single(), config ?? new BlackboxConfig());

    [Fact]
    public void Summary_HoldsTheEvidence_ButNoPromptText()
    {
        using var p = new TempProject();
        new SessionBuilder(p).Start("feature/ORD-12-retry").Prompt("xyzzy secret: make the retry count 5 (HLR-012)")
            .Edit("src/Orders/OrderService.cs", "int retries = 5;").At(5).Test().Stop();
        var s = Build(p);
        var json = s.ToJsonString();

        Assert.DoesNotContain("xyzzy", json);
        Assert.DoesNotContain("retry count", json);
        Assert.Equal(1, s.I("schema"));
        Assert.Equal(("sess-0001", "feature/ORD-12-retry", "VERIFIED"), (s.S("session"), s.S("branch"), s.S("verification")));
        Assert.Equal(["HLR-012", "ORD-12"], s["requirement_ids"]!.AsArray().Select(n => n!.GetValue<string>()));
        var file = s["files"]!.AsArray().Single()!;
        Assert.Equal(("src/Orders/OrderService.cs", 1), (file.S("path"), file.I("edits")));
        Assert.StartsWith("sha256:", file.S("after_hash"));
        Assert.Equal(["HLR-012"], file["requirement_ids"]!.AsArray().Select(n => n!.GetValue<string>()));
        var test = s["tests"]!.AsArray().Single()!;
        Assert.Equal(("dotnet test", 0, 5), (test.S("command"), test.I("exit_code"), test.O("counts").I("t")));
        Assert.Equal(SessionLog.LoadAll(p.Root).Single().Records[^1].S("hash"), s.O("chain").S("head"));
    }

    [Fact]
    public void Summary_TestCommandsAreRedacted()
    {
        using var p = new TempProject();
        new SessionBuilder(p).Start().Prompt("go").Edit("src/A.cs", "x")
            .Command("dotnet test --api-key ghp_abcdefghijklmnopqrstuvwxyz0123456789", kind: "TestCompleted", output: "Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1");
        Assert.DoesNotContain("ghp_abcdefghijklmnopqrstuvwxyz0123456789", Build(p).ToJsonString());
    }

    [Fact]
    public void VerifySummary_AcceptsAPrefix_AndCatchesAChangedHead()
    {
        using var p = new TempProject();
        var b = new SessionBuilder(p).Start().Prompt("go").Edit("src/A.cs", "x");
        var summary = Build(p);
        b.Test();
        var log = SessionLog.LoadAll(p.Root).Single();
        Assert.Null(Summaries.Verify(summary, log)); // the log grew after the summary: still consistent

        summary["chain"]!["head"] = "sha256:0000";
        Assert.Contains("does not match", Summaries.Verify(summary, log));
    }

    [Fact]
    public void SessionEnd_WritesTheSummary()
    {
        using var p = new TempProject();
        Directory.CreateDirectory(p.Path(".blackbox", "sessions"));
        foreach (var evt in new[] { "SessionStart", "SessionEnd" })
        {
            var input = new JsonObject { ["session_id"] = "s1", ["cwd"] = p.Root, ["hook_event_name"] = evt, ["source"] = "startup", ["reason"] = "other" };
            HookRecorder.Record("", input.ToJsonString(), p.Root, "t", DateTimeOffset.UnixEpoch);
        }
        var summary = JsonNode.Parse(File.ReadAllText(p.Path(".blackbox", "summaries", "s1.json")))!;
        Assert.Equal(2, summary["chain"]!["records"]!.GetValue<int>());
    }
}

public class CheckTests
{
    // A git repo with one base commit; tests add sessions and commits on top.
    private static (TempProject P, string Base) Repo()
    {
        var p = new TempProject();
        p.GitInit();
        Directory.CreateDirectory(p.Path(".blackbox", "sessions"));
        File.WriteAllText(p.Path("README.md"), "demo\n");
        p.Git("add", "-A");
        p.Git("commit", "-q", "-m", "base");
        return (p, Investigator.Git(p.Root, "rev-parse", "HEAD").Trim());
    }

    private static void Commit(TempProject p, string message)
    {
        p.Git("add", "-A", "--", ".", ":!.blackbox");
        p.Git("commit", "-q", "-m", message);
    }

    private static CheckReport Run(TempProject p, string? baseRef, BlackboxConfig? config = null) =>
        Checker.Run(p.Root, config ?? new BlackboxConfig(), new CheckOptions(baseRef, "HEAD"));

    [Fact]
    public void SeveralSessionsWithTheSameContent_TheLastOneIsBehindTheChange()
    {
        var (p, b) = Repo();
        using var _ = p;
        // An older session wrote the same content and ended STALE; the newer one is the change being checked.
        new SessionBuilder(p, "sess-0old").At(0).Start().Prompt("go").Edit("src/A.cs", "x").Test().Edit("src/A.cs", "int a = 5;").Stop();
        new SessionBuilder(p, "sess-1new").At(30).Start().Prompt("ORD-1 go").Edit("src/A.cs", "int a = 5;").Test().Stop();
        Commit(p, "a");

        var r = Run(p, b);
        Assert.Equal(["sess-1new"], r.Files.Single().Sessions);
        Assert.Empty(r.Findings);
    }

    [Fact]
    public void Verified_WithAnId_Passes_WithNoFindings()
    {
        var (p, b) = Repo();
        using var _ = p;
        new SessionBuilder(p).Start().Prompt("ORD-12 make the retry count 5").Edit("src/Order.cs", "int retries = 5;").Test().Stop();
        Commit(p, "retry count");

        var r = Run(p, b);
        Assert.True(r.Passed);
        Assert.Empty(r.Findings);
        Assert.Equal("raw", r.Evidence);
        var f = r.Files.Single();
        Assert.Equal(("src/Order.cs", "exact"), (f.Path, f.Match));
    }

    [Fact]
    public void Stale_FailsTheFreshRule_ByDefault()
    {
        var (p, b) = Repo();
        using var _ = p;
        new SessionBuilder(p).Start().Prompt("ORD-1 go").Edit("src/A.cs", "x").Test().Edit("src/A.cs", "y").Stop();
        Commit(p, "a");

        var r = Run(p, b);
        Assert.False(r.Passed);
        var f = Assert.Single(r.Findings, x => x.Rule == "fresh");
        Assert.Equal("fail", f.Level);
        Assert.Contains("STALE", f.Message);
    }

    [Fact]
    public void Requirement_WarnsByDefault_AndAcceptsPromptBranchOrCommitIds()
    {
        var (p, b) = Repo();
        using var _ = p;
        new SessionBuilder(p).Start().Prompt("add order").Edit("src/Order.cs", "class Order { }").Test().Stop();
        Commit(p, "order");

        var r = Run(p, b);
        Assert.True(r.Passed); // requirement is warn by default
        Assert.Equal(("requirement", "warn"), (r.Findings.Single().Rule, r.Findings.Single().Level));

        p.Git("commit", "-q", "--amend", "-m", "order (ORD-9)");
        Assert.Empty(Run(p, b).Findings);

        var (q, qb) = Repo();
        using var __ = q;
        new SessionBuilder(q).Start("feature/HLR-012-nav").Prompt("add waypoint").Edit("src/Nav.cs", "class Waypoint { }").Test().Stop();
        Commit(q, "waypoint");
        Assert.Empty(Run(q, qb).Findings);
    }

    [Fact]
    public void Tests_NeedsAPassingRunAfterTheChange_NotATouchedTestFile()
    {
        var (p, b) = Repo();
        using var _ = p;
        new SessionBuilder(p).Start().Prompt("ORD-1 go").Edit("src/A.cs", "x").Edit("tests/ATests.cs", "void T() { } ").Stop();
        Commit(p, "a");

        var r = Run(p, b, new BlackboxConfig { CheckRules = new() { ["tests"] = "fail", ["fresh"] = "off" } });
        Assert.False(r.Passed);
        Assert.Contains(r.Findings, f => f.Rule == "tests" && f.File == "src/A.cs");
        Assert.DoesNotContain(r.Findings, f => f.File == "tests/ATests.cs");
    }

    [Fact]
    public void Unrecorded_IsOffByDefault_AndListsHumanChangesWhenOn()
    {
        var (p, b) = Repo();
        using var _ = p;
        Directory.CreateDirectory(p.Path("src"));
        File.WriteAllText(p.Path("src", "Human.cs"), "class Human { }\n");
        File.WriteAllText(p.Path("docs.md"), "notes\n");
        Commit(p, "by hand");

        Assert.Empty(Run(p, b).Findings);
        var on = Run(p, b, new BlackboxConfig { CheckRules = new() { ["unrecorded"] = "warn" } });
        var f = Assert.Single(on.Findings);
        Assert.Equal(("unrecorded", "src/Human.cs"), (f.Rule, f.File)); // docs are not source
    }

    [Fact]
    public void SummariesAlone_GiveTheSameAnswer_AsRawLogs()
    {
        var (p, b) = Repo();
        using var _ = p;
        new SessionBuilder(p).Start().Prompt("go").Edit("src/A.cs", "x").Test().Edit("src/A.cs", "y").Stop();
        Commit(p, "a");
        var raw = Run(p, b);
        Summaries.WriteAll(p.Root, new BlackboxConfig());
        Directory.Delete(p.Path(".blackbox", "sessions"), recursive: true);

        var fromSummaries = Run(p, b);
        Assert.Equal("summaries", fromSummaries.Evidence);
        Assert.Equal(raw.Findings.Select(f => (f.Rule, f.Level, f.File)), fromSummaries.Findings.Select(f => (f.Rule, f.Level, f.File)));
    }

    [Fact]
    public void ASummaryThatDisagreesWithItsLog_FailsIntegrity()
    {
        var (p, b) = Repo();
        using var _ = p;
        new SessionBuilder(p).Start().Prompt("ORD-1 go").Edit("src/A.cs", "x").Test().Stop();
        Commit(p, "a");
        Summaries.WriteAll(p.Root, new BlackboxConfig());
        var path = p.Path(".blackbox", "summaries", "sess-0001.json");
        var s = JsonNode.Parse(File.ReadAllText(path))!;
        s["verification"] = "VERIFIED";
        s["chain"]!["head"] = "sha256:forged";
        File.WriteAllText(path, s.ToJsonString());

        var r = Run(p, b);
        Assert.False(r.Passed);
        Assert.Contains(r.Findings, f => f.Rule == "integrity" && f.Level == "fail");
    }

    [Fact]
    public void NoBase_ChecksEverySession()
    {
        var (p, _) = Repo();
        using var __ = p;
        new SessionBuilder(p).Start().Prompt("go").Edit("src/A.cs", "x").Test().Edit("src/A.cs", "y").Stop();
        var r = Run(p, null);
        Assert.Contains(r.Findings, f => f.Rule == "fresh");
    }

    [Fact]
    public void LegacyFlags_MapToTheNewRules()
    {
        var c = new BlackboxConfig();
        var rules = Checker.Rules(c, legacyTrace: @"REQ-\d+", legacyTests: true);
        Assert.Equal(("fail", "fail"), (rules["requirement"], rules["tests"]));
        Assert.Equal(@"REQ-\d+", Checker.Extractor(c, @"REQ-\d+").Pattern);
    }

    [Fact]
    public void Json_HasAStableSchema()
    {
        var (p, b) = Repo();
        using var _ = p;
        new SessionBuilder(p).Start().Prompt("ORD-12 go").Edit("src/A.cs", "x").Test().Stop();
        Commit(p, "a");
        var json = Run(p, b).ToJson();
        Assert.Equal(1, json.I("schema"));
        Assert.Equal(["schema", "passed", "evidence", "base", "head", "merge_base", "rules", "findings", "files", "sessions"], json.Select(k => k.Key));
        var session = json["sessions"]![0]!;
        Assert.Equal(["id", "start", "end", "branch", "verification", "requirement_ids", "prompts", "guard_blocks", "files"], session.AsObject().Select(k => k.Key));
    }
}
