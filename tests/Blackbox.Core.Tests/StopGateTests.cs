using System.Text.Json.Nodes;
using Blackbox.Core;
using Blackbox.Tests.Shared;

namespace Blackbox.Core.Tests;

public class FreshnessGamingTests
{
    private static Freshness F(TempProject p, BlackboxConfig? config = null) =>
        SessionAnalysis.ComputeFreshness(SessionLog.LoadAll(p.Root).Single().Records, config ?? new BlackboxConfig());

    private static SessionBuilder Changed(TempProject p) =>
        new SessionBuilder(p).Start().Prompt("go").Edit("src/A.cs", "int a = 1;");

    [Fact]
    public void ZeroTestRun_DoesNotVerify()
    {
        using var p = new TempProject();
        Changed(p).Command("dotnet test --filter NonExistent", kind: "TestCompleted", output: "Passed!  - Failed:     0, Passed:     0, Skipped:     0, Total:     0");
        var f = F(p);
        Assert.Equal(VerificationState.Unverified, f.State);
        Assert.Contains("executed 0 tests", f.Message);
    }

    [Theory]
    [InlineData("No test matches the given testcase filter `FullyQualifiedName~Nope` in C:\\repo\\bin\\T.dll")]
    [InlineData("========================= no tests ran in 0.01s =========================")]
    [InlineData("No tests found, exiting with code 0")]
    public void NoTestsMatched_CountsAsZero(string output)
    {
        using var p = new TempProject();
        Changed(p).Command("dotnet test", kind: "TestCompleted", output: output);
        Assert.Equal(VerificationState.Unverified, F(p).State);
    }

    [Fact]
    public void ZeroTestRun_AfterAPass_LeavesTheChangeStale()
    {
        using var p = new TempProject();
        Changed(p).Test().Edit("src/A.cs", "int a = 2;")
            .Command("dotnet test --filter Nope", kind: "TestCompleted", output: "Passed!  - Failed:     0, Passed:     0, Skipped:     0, Total:     0");
        var f = F(p);
        Assert.Equal(VerificationState.Stale, f.State);
        Assert.Contains("executed 0 tests", f.Message);
    }

    [Theory]
    [InlineData("dotnet test --filter OrderTests")]
    [InlineData("pytest -k retry")]
    [InlineData("npx jest -t retry")]
    [InlineData("npx jest --testNamePattern retry")]
    public void FilteredRun_IsPartial(string command)
    {
        using var p = new TempProject();
        Changed(p).Command(command, kind: "TestCompleted", output: "Passed!  - Failed:     0, Passed:     3, Skipped:     0, Total:     3");
        var f = F(p);
        Assert.Equal(VerificationState.Partial, f.State);
        Assert.Equal("PARTIAL", f.Label);
        Assert.Contains("filtered", f.Message);
        Assert.Equal(VerificationState.Verified, F(p, new BlackboxConfig { FilteredRuns = "full" }).State);
    }

    [Fact]
    public void UnparseableOutput_CountsAsARun_WithoutInventedCounts()
    {
        using var p = new TempProject();
        Changed(p).Command("make test", kind: "TestCompleted", output: "all good");
        Assert.Equal(VerificationState.Verified, F(p).State);
    }

    [Fact]
    public void MinTests_IsConfigurable()
    {
        using var p = new TempProject();
        Changed(p).Test(output: "Passed!  - Failed:     0, Passed:     2, Skipped:     0, Total:     2");
        Assert.Equal(VerificationState.Verified, F(p).State);
        Assert.Equal(VerificationState.Unverified, F(p, new BlackboxConfig { MinTests = 3 }).State);
    }

    [Fact]
    public void OldConfig_WithoutNewFields_Loads()
    {
        using var p = new TempProject();
        File.WriteAllText(p.Path("config.json"), """{ "version": 1, "record_prompts": "full" }""");
        var c = BlackboxConfig.Load(p.Path("config.json"));
        Assert.Equal((1, "partial"), (c.MinTests, c.FilteredRuns));
        var s = GateSettings.From(c);
        Assert.Equal(("off", false, 2), (s.Mode, s.OnUnverified, s.MaxBlocks));
    }

    [Fact]
    public void GateSettings_ReadsConfig_AndTreatsTyposAsOff()
    {
        using var p = new TempProject();
        File.WriteAllText(p.Path("config.json"), """{ "guard": { "stop_gate": "block", "stop_gate_on_unverified": true, "max_blocks_per_change": 3 }, "verification": { "min_tests": 2, "filtered_runs": "full" } }""");
        var c = BlackboxConfig.Load(p.Path("config.json"));
        Assert.Equal(("block", true, 3), (GateSettings.From(c).Mode, GateSettings.From(c).OnUnverified, GateSettings.From(c).MaxBlocks));
        Assert.Equal((2, "full"), (c.MinTests, c.FilteredRuns));

        File.WriteAllText(p.Path("config.json"), """{ "guard": { "stop_gate": "blokc" } }""");
        Assert.Equal("off", GateSettings.From(BlackboxConfig.Load(p.Path("config.json"))).Mode);
    }
}

public class StopGateDecisionTests
{
    private static Freshness Fresh(VerificationState s) => new(s, null, null, s.ToString());

    [Theory]
    // state, mode, on_unverified, source changed, blocks so far, expected
    [InlineData(VerificationState.Verified, "block", false, true, 0, GateAction.None)]
    [InlineData(VerificationState.Partial, "block", false, true, 0, GateAction.None)]
    [InlineData(VerificationState.Stale, "block", false, true, 0, GateAction.Block)]
    [InlineData(VerificationState.Failed, "block", false, true, 1, GateAction.Block)]
    [InlineData(VerificationState.Stale, "block", false, true, 2, GateAction.GaveUp)]
    [InlineData(VerificationState.Stale, "warn", false, true, 0, GateAction.Warn)]
    [InlineData(VerificationState.Stale, "warn", false, true, 5, GateAction.Warn)]
    [InlineData(VerificationState.Stale, "off", false, true, 0, GateAction.None)]
    [InlineData(VerificationState.Unverified, "block", false, true, 0, GateAction.None)]
    [InlineData(VerificationState.Unverified, "block", true, true, 0, GateAction.Block)]
    [InlineData(VerificationState.Unverified, "block", true, false, 0, GateAction.None)]
    [InlineData(VerificationState.Unverified, "warn", true, true, 0, GateAction.Warn)]
    public void DecisionTable(VerificationState state, string mode, bool onUnverified, bool sourceChanged, int blocks, GateAction expected)
    {
        var d = StopGate.Decide(Fresh(state), sourceChanged, blocks, new GateSettings(mode, onUnverified, 2), "bbx: reason");
        Assert.Equal(expected, d.Action);
        if (expected == GateAction.Block)
        {
            Assert.Equal(blocks + 1, d.BlockNo);
        }
    }

    [Fact]
    public void MaxBlocks_IsConfigurable() =>
        Assert.Equal(GateAction.Block, StopGate.Decide(Fresh(VerificationState.Stale), true, 2, new GateSettings("block", false, 3), "r").Action);
}

public class StopGateRunTests
{
    private static BlackboxConfig Block(int max = 2) => new() { Guard = JsonNode.Parse($$"""{ "stop_gate": "block", "max_blocks_per_change": {{max}} }""") };

    private static GateDecision Stop(TempProject p, SessionBuilder b, BlackboxConfig config)
    {
        b.Stop();
        return StopGate.Run(p.Root, "sess-0001", config, "test", DateTimeOffset.UnixEpoch)!;
    }

    private static List<JsonObject> Records(TempProject p) => [.. SessionLog.LoadAll(p.Root).Single().Records];

    [Fact]
    public void Stale_Blocks_WithAnActionableReason_AndRecordsIt()
    {
        using var p = new TempProject();
        var b = new SessionBuilder(p).Start().Prompt("Make the retry count 5").Edit("src/Orders/OrderService.cs", "int retries = 3;").At(10).Test().At(11).Edit("src/Orders/OrderService.cs", "int retries = 5;");
        var d = Stop(p, b, Block());

        Assert.Equal((GateAction.Block, VerificationState.Stale, 1), (d.Action, d.State, d.BlockNo));
        Assert.Equal("bbx: verification is STALE. src/Orders/OrderService.cs changed at 10:11:00, after the last passing test run at 10:10:00. Run the tests (e.g. \"dotnet test\") before finishing, or explain why tests can't run.", d.Reason);
        var r = Records(p)[^1];
        Assert.Equal(("StopGate", "GuardBlocked", "STALE", 1), (r.Event(), r.Kind(), r.O("data").S("state"), r.O("data").I("block_no")));
        Assert.True(SessionLog.LoadAll(p.Root).Single().Verify.Ok);
    }

    [Fact]
    public void Failed_Reason_HasTheFailureCount()
    {
        using var p = new TempProject();
        var b = new SessionBuilder(p).Start().Prompt("go").Edit("src/A.cs", "x").Test(pass: false, output: "Failed!  - Failed:     2, Passed:     3, Skipped:     0, Total:     5");
        Assert.Equal("bbx: the last test run failed (2 failed). Fix the failures or explain them before finishing.", Stop(p, b, Block()).Reason);
    }

    [Fact]
    public void NoTestCommandSeen_SuggestsConfiguringOne()
    {
        using var p = new TempProject();
        var b = new SessionBuilder(p).Start().Prompt("go").Edit("src/A.cs", "x");
        var config = new BlackboxConfig { Guard = JsonNode.Parse("""{ "stop_gate": "block", "stop_gate_on_unverified": true }""") };
        var d = Stop(p, b, config);
        Assert.Equal(GateAction.Block, d.Action);
        Assert.EndsWith("If this project uses a custom test command, add it to .blackbox/config.json under commands.test.", d.Reason);
    }

    [Fact]
    public void Counter_IsPerChangePeriod_AndResetsOnAPassingRun()
    {
        using var p = new TempProject();
        var b = new SessionBuilder(p).Start().Prompt("go").Edit("src/A.cs", "x");
        var config = new BlackboxConfig { Guard = JsonNode.Parse("""{ "stop_gate": "block", "stop_gate_on_unverified": true }""") };

        Assert.Equal(GateAction.Block, Stop(p, b, config).Action);
        Assert.Equal(GateAction.Block, Stop(p, b, config).Action);
        Assert.Equal(GateAction.GaveUp, Stop(p, b, config).Action);
        Assert.Equal("GuardGaveUp", Records(p)[^1].Kind());

        b.Test().Edit("src/A.cs", "y");
        var again = Stop(p, b, config);
        Assert.Equal((GateAction.Block, 1), (again.Action, again.BlockNo));
    }

    [Fact]
    public void Verified_IsSilent_AndRecordsNothing()
    {
        using var p = new TempProject();
        var b = new SessionBuilder(p).Start().Prompt("go").Edit("src/A.cs", "x").Test();
        Assert.Equal(GateAction.None, Stop(p, b, Block()).Action);
        Assert.Equal("AgentStopped", Records(p)[^1].Kind());
    }

    [Fact]
    public void Warn_RecordsButDoesNotBlock()
    {
        using var p = new TempProject();
        var b = new SessionBuilder(p).Start().Prompt("go").Edit("src/A.cs", "x").Test().Edit("src/A.cs", "y");
        var d = Stop(p, b, new BlackboxConfig { Guard = JsonNode.Parse("""{ "stop_gate": "warn" }""") });
        Assert.Equal(GateAction.Warn, d.Action);
        Assert.Equal("GuardWarned", Records(p)[^1].Kind());
    }

    [Fact]
    public void GuardRecords_DoNotChangeFreshnessPromptsOrAttribution()
    {
        using var p = new TempProject();
        var b = new SessionBuilder(p).Start().Prompt("go").Edit("src/A.cs", "int a = 1;").Test().Edit("src/A.cs", "int a = 2;");
        var before = new SessionAnalysis(SessionLog.LoadAll(p.Root).Single(), new BlackboxConfig());
        Stop(p, b, Block());
        var after = new SessionAnalysis(SessionLog.LoadAll(p.Root).Single(), new BlackboxConfig());

        Assert.Equal(before.Freshness.State, after.Freshness.State);
        Assert.Equal(before.PromptCount, after.PromptCount);
        Assert.Equal(100, Provenance.Blame(p.Root, "src/A.cs", SessionLog.LoadAll(p.Root)).AiPercent);
        Assert.Contains("bbx stopped \"done\": STALE (1/2)", SessionAnalysis.Describe(SessionLog.LoadAll(p.Root).Single().Records[^1]));
    }

    [Fact]
    public void StateFile_IsRebuilt_WhenMissingCorruptOrOutOfStep()
    {
        using var p = new TempProject();
        var b = new SessionBuilder(p).Start().Prompt("go").Edit("src/A.cs", "x").Test().Edit("src/A.cs", "y");
        b.Stop();
        var config = new BlackboxConfig { Guard = JsonNode.Parse("""{ "stop_gate": "warn" }""") };
        var state = GateState.PathFor(p.Path(".blackbox"), "sess-0001");

        var first = StopGate.Run(p.Root, "sess-0001", config, "t", DateTimeOffset.UnixEpoch)!;
        Assert.True(File.Exists(state));

        File.WriteAllText(state, "{ not json");
        Assert.Equal(first.State, StopGate.Run(p.Root, "sess-0001", config, "t", DateTimeOffset.UnixEpoch)!.State);

        var json = JsonNode.Parse(File.ReadAllText(state))!.AsObject();
        json["seq"] = 1;
        File.WriteAllText(state, json.ToJsonString());
        Assert.Equal(first.State, StopGate.Run(p.Root, "sess-0001", config, "t", DateTimeOffset.UnixEpoch)!.State);

        File.Delete(state);
        Assert.Equal(first.State, StopGate.Run(p.Root, "sess-0001", config, "t", DateTimeOffset.UnixEpoch)!.State);
    }

    [Fact]
    public void StateFile_FollowsEveryAppend_AndMatchesAFullRead()
    {
        using var p = new TempProject();
        Directory.CreateDirectory(p.Path(".blackbox", "sessions"));
        File.WriteAllText(p.Path(".blackbox", "config.json"), """{ "guard": { "stop_gate": "warn" } }""");
        var payloads = new[]
        {
            new JsonObject { ["session_id"] = "s1", ["cwd"] = p.Root, ["hook_event_name"] = "SessionStart", ["source"] = "startup" },
            new JsonObject { ["session_id"] = "s1", ["cwd"] = p.Root, ["hook_event_name"] = "UserPromptSubmit", ["prompt"] = "go" },
            new JsonObject
            {
                ["session_id"] = "s1", ["cwd"] = p.Root, ["hook_event_name"] = "PostToolUse", ["tool_name"] = "Write",
                ["tool_input"] = new JsonObject { ["file_path"] = p.Path("src", "A.cs"), ["content"] = "x\n" }, ["tool_response"] = new JsonObject { ["type"] = "create" },
            },
        };
        foreach (var payload in payloads)
        {
            HookRecorder.Record("", payload.ToJsonString(), p.Root, "t", DateTimeOffset.UnixEpoch);
        }
        var state = JsonNode.Parse(File.ReadAllText(GateState.PathFor(p.Path(".blackbox"), "s1")))!;
        var last = SessionLog.LoadAll(p.Root).Single().Records[^1];
        Assert.Equal((last.Seq(), last.S("hash")), (state["seq"]!.GetValue<int>(), state["hash"]!.GetValue<string>()));
        Assert.Equal(VerificationState.Unverified, GateState.Load(p.Path(".blackbox"), "s1", new BlackboxConfig()).Freshness(new BlackboxConfig()).State);
    }

    [Fact]
    public void TestFilesEditedSinceThePass_AreListed()
    {
        using var p = new TempProject();
        new SessionBuilder(p).Start().Prompt("go").Edit("src/A.cs", "x").Test().Edit("tests/ATests.cs", "Assert.True(true);").Edit("src/A.cs", "y");
        var t = new FreshnessTracker(new BlackboxConfig());
        foreach (var r in SessionLog.LoadAll(p.Root).Single().Records)
        {
            t.Add(r);
        }
        Assert.Equal(["tests/ATests.cs"], t.TestFilesSincePass);
    }
}

public class StopGateOffTests
{
    [Fact]
    public void GateOff_WritesNoStateFile_AndTurningItOnLaterRebuilds()
    {
        using var p = new TempProject();
        Directory.CreateDirectory(p.Path(".blackbox", "sessions"));
        var b = new JsonObject { ["session_id"] = "s1", ["cwd"] = p.Root, ["hook_event_name"] = "SessionStart", ["source"] = "startup" };
        HookRecorder.Record("", b.ToJsonString(), p.Root, "t", DateTimeOffset.UnixEpoch);
        Assert.False(Directory.Exists(p.Path(".blackbox", "state")));

        var config = new BlackboxConfig { Guard = JsonNode.Parse("""{ "stop_gate": "block" }""") };
        Assert.Equal(GateAction.None, StopGate.Run(p.Root, "s1", config, "t", DateTimeOffset.UnixEpoch)!.Action);
        Assert.True(File.Exists(GateState.PathFor(p.Path(".blackbox"), "s1")));
    }
}
