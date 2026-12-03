using System.Text;
using System.Text.Json.Nodes;
using Blackbox.Core;
using Blackbox.Tests.Shared;

namespace Blackbox.Core.Tests;

public class RtmTests
{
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

    private static RtmReport Build(TempProject p, string? baseRef) =>
        Rtm.Build(p.Root, new BlackboxConfig(), new CheckOptions(baseRef));

    [Fact]
    public void OneIdManySessions_ManyIdsOneSession_AndUnlinkedChanges()
    {
        var (p, b) = Repo();
        using var _ = p;
        new SessionBuilder(p, "sess-aaaa").Start().Prompt("ORD-12 retry in the service").Edit("src/Orders/OrderService.cs", "int retries = 5;").Test().Stop();
        new SessionBuilder(p, "sess-bbbb").Start().Prompt("ORD-12 and HLR-012: shared retry policy").Edit("src/Orders/Retry.cs", "class Retry { }").Test().Stop();
        new SessionBuilder(p, "sess-cccc").Start().Prompt("tidy up").Edit("src/Util.cs", "static class Util { }").Test().Stop();
        Commit(p, "work");

        var r = Build(p, b);
        var ord = r.Rows.Single(x => x.Requirement == "ORD-12");
        Assert.Equal(["sess-aaaa", "sess-bbbb"], ord.Sessions);
        Assert.Equal(["src/Orders/OrderService.cs", "src/Orders/Retry.cs"], ord.Files);
        Assert.Equal("VERIFIED", ord.Status);
        Assert.StartsWith("dotnet test: 5 passed (", ord.TestEvidence);
        Assert.Single(ord.Commits);

        var hlr = r.Rows.Single(x => x.Requirement == "HLR-012");
        Assert.Equal(["src/Orders/Retry.cs"], hlr.Files);

        Assert.Equal("src/Util.cs", Assert.Single(r.Unlinked).File);
    }

    [Fact]
    public void Status_IsTheWorstOfTheSessions_AndShowsPartialAndStale()
    {
        var (p, b) = Repo();
        using var _ = p;
        new SessionBuilder(p, "sess-aaaa").Start().Prompt("SRS-4.2.1 parser").Edit("src/Parser.cs", "class Parser { }")
            .Command("dotnet test --filter Parser", kind: "TestCompleted", output: "Passed!  - Failed:     0, Passed:     2, Skipped:     0, Total:     2").Stop();
        new SessionBuilder(p, "sess-bbbb").Start().Prompt("HLR-012 waypoint").Edit("src/Nav.cs", "class W { }").Test().Edit("src/Nav.cs", "class Waypoint { }").Stop();
        Commit(p, "work");

        var r = Build(p, b);
        Assert.Equal("PARTIAL", r.Rows.Single(x => x.Requirement == "SRS-4.2.1").Status);
        Assert.Equal("STALE", r.Rows.Single(x => x.Requirement == "HLR-012").Status);
    }

    [Fact]
    public void Csv_OpensInExcel_WithEscapingAndBom()
    {
        var report = new RtmReport(null, "HEAD",
            [new RtmRow("ÇAĞ-1", ["s1"], ["src/a,b.cs", "src/\"q\".cs"], "`dotnet test` 1 passed @ 10:00", "VERIFIED", [])], []);
        var bytes = Rtm.Csv(report);
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);
        var text = Encoding.UTF8.GetString(bytes[3..]);
        Assert.StartsWith("Requirement,Sessions,Files changed,Test evidence,Status,Commits\r\n", text);
        Assert.Contains("ÇAĞ-1,s1,\"src/a,b.cs; src/\"\"q\"\".cs\",`dotnet test` 1 passed @ 10:00,VERIFIED,\r\n", text);
    }

    [Fact]
    public void Markdown_EscapesRepoContent()
    {
        var report = new RtmReport(null, "HEAD",
            [new RtmRow("<b>X-1</b>", ["s1"], ["![p](https://evil.example/x.png)"], "rm `id`: 1 passed @ 10:00 @team", "VERIFIED", [])],
            [new RtmUnlinked("a|b.cs", ["s2"])]);
        var md = Rtm.Markdown(report);
        Assert.DoesNotContain("<b>", md);
        Assert.Contains("`![p](https://evil.example/x.png)`", md); // inside a code span it can't render
        Assert.Contains("@​team", md);
        Assert.Contains("`a\\|b.cs`", md);
    }

    [Fact]
    public void Outputs_CarryTheHonestyNote_AndNoPromptText()
    {
        var (p, b) = Repo();
        using var _ = p;
        new SessionBuilder(p).Start().Prompt("xyzzy secret plan ORD-1").Edit("src/A.cs", "x").Test().Stop();
        Commit(p, "a");
        var r = Build(p, b);

        var md = Rtm.Markdown(r);
        Assert.Contains("It is not a DO-178C trace matrix and does not show that requirements are met.", md);
        Assert.Contains("| ORD-1 |", md);
        var json = Rtm.Json(r).ToJsonString();
        foreach (var output in new[] { md, json, Encoding.UTF8.GetString(Rtm.Csv(r)) })
        {
            Assert.DoesNotContain("xyzzy", output);
        }
        Assert.Equal(1, Rtm.Json(r).I("schema"));
    }
}

public class AgentTraceTests
{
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

    [Fact]
    public void Record_FollowsThePublishedSchemaShape()
    {
        var (p, _) = Repo();
        using var __ = p;
        new SessionBuilder(p).Start().Prompt("xyzzy ORD-1").Edit("src/A.cs", "class A", "{", "    int x = 1;", "    int y = 2;", "}").Test().Stop();
        File.AppendAllText(p.Path("src", "A.cs"), "// human line\n");
        p.Git("add", "-A", "--", ".", ":!.blackbox");
        p.Git("commit", "-q", "-m", "a");

        var t = AgentTrace.Export(p.Root, new BlackboxConfig(), new AgentTraceOptions(null, null, null), "0.4.0", DateTimeOffset.Parse("2026-12-03T12:00:00Z"));

        Assert.Equal(["version", "id", "timestamp", "vcs", "tool", "files", "metadata"], t.Select(kv => kv.Key));
        Assert.Matches(@"^[0-9]+\.[0-9]+$", t.S("version"));
        Assert.True(Guid.TryParse(t.S("id"), out _));
        Assert.Equal("2026-12-03T12:00:00Z", t.S("timestamp"));
        Assert.Equal("git", t.O("vcs").S("type"));
        Assert.Equal(Investigator.Git(p.Root, "rev-parse", "HEAD").Trim(), t.O("vcs").S("revision"));
        Assert.Equal(("agent-blackbox", "0.4.0"), (t.O("tool").S("name"), t.O("tool").S("version")));

        var file = t["files"]!.AsArray().Single()!.AsObject();
        Assert.Equal(["path", "conversations"], file.Select(kv => kv.Key));
        Assert.Equal("src/A.cs", file.S("path"));
        var conv = file["conversations"]!.AsArray().Single()!.AsObject();
        Assert.Equal("ai", conv.O("contributor").S("type"));
        var ranges = conv["ranges"]!.AsArray().Select(r => (r!.I("start_line"), r.I("end_line"))).ToList();
        Assert.Equal([(1, 5)], ranges); // the agent's lines, braces included; the human line 6 is not in a range
        Assert.Equal("urn:agent-blackbox:session:sess-0001", conv["related"]![0]!.S("url"));

        Assert.Equal("VERIFIED", t.O("metadata").O("dev.agent-blackbox")!["sessions"]![0]!.S("verification"));
        Assert.DoesNotContain("xyzzy", t.ToJsonString());
    }

    [Fact]
    public void SessionFilter_AndEmptyExport()
    {
        var (p, _) = Repo();
        using var __ = p;
        new SessionBuilder(p, "sess-aaaa").Start().Prompt("a").Edit("src/A.cs", "class A { }").Stop();
        new SessionBuilder(p, "sess-bbbb").Start().Prompt("b").Edit("src/B.cs", "class B { }").Stop();
        var only = AgentTrace.Export(p.Root, new BlackboxConfig(), new AgentTraceOptions("sess-bbbb", null, null), "t", DateTimeOffset.UnixEpoch);
        Assert.Equal(["src/B.cs"], only["files"]!.AsArray().Select(f => f!.S("path")));

        using var empty = new TempProject();
        empty.GitInit();
        Directory.CreateDirectory(empty.Path(".blackbox", "sessions"));
        var none = AgentTrace.Export(empty.Root, new BlackboxConfig(), new AgentTraceOptions(null, null, null), "t", DateTimeOffset.UnixEpoch);
        Assert.Empty(none["files"]!.AsArray());
        Assert.Null(none["vcs"]); // no commit yet: vcs is optional, so it is left out
    }

    [Fact]
    public void ModelId_UsesTheModelsDevConvention_WhenRecorded()
    {
        var (p, _) = Repo();
        using var __ = p;
        new SessionBuilder(p).Add("SessionStart", "SessionStarted", null, new JsonObject { ["source"] = "startup", ["model"] = "claude-opus-5-5" }, "system")
            .Prompt("go").Edit("src/A.cs", "class A { }").Stop();
        var t = AgentTrace.Export(p.Root, new BlackboxConfig(), new AgentTraceOptions(null, null, null), "t", DateTimeOffset.UnixEpoch);
        Assert.Equal("anthropic/claude-opus-5-5", t["files"]![0]!["conversations"]![0]!["contributor"]!.S("model_id"));
    }
}
