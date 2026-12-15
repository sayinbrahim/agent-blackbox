using System.Text;
using Blackbox.Core;
using Blackbox.Tests.Shared;

namespace Blackbox.Core.Tests;

public class AuditTests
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

    private static AuditReport Build(TempProject p, string? b) => Audit.Build(p.Root, new BlackboxConfig(), new CheckOptions(b));

    [Fact]
    public void CleanChange_Passes_WithRtmChainsAndAttribution()
    {
        var (p, b) = Repo();
        using var _ = p;
        new SessionBuilder(p, "sess-aaaa").Start().Prompt("ORD-12 retry").Edit("src/Orders/OrderService.cs", "int retries = 5;", "int delay = 100;").Test().Stop();
        Commit(p, "work");

        var r = Build(p, b);

        Assert.True(r.Passed);
        Assert.True(r.IntegrityOk);
        Assert.Equal(Investigator.Git(p.Root, "rev-parse", "HEAD").Trim(), r.HeadCommit);
        Assert.Equal("ORD-12", Assert.Single(r.Rtm.Rows).Requirement);
        var chain = Assert.Single(r.Chains);
        Assert.True(chain.Ok);
        var file = Assert.Single(r.Attribution);
        Assert.Equal("src/Orders/OrderService.cs", file.Path);
        Assert.Equal(2, file.AiLines);
        Assert.Equal(0, file.HumanLines);
    }

    [Fact]
    public void HumanEditAfterTheAgent_CountsAsHuman()
    {
        var (p, b) = Repo();
        using var _ = p;
        new SessionBuilder(p, "sess-aaaa").Start().Prompt("ORD-12 retry").Edit("src/A.cs", "int retries = 5;").Test().Stop();
        File.AppendAllText(p.Path("src", "A.cs"), "int byHand = 1;\n");
        Commit(p, "work");

        var file = Assert.Single(Build(p, b).Attribution);
        Assert.Equal(1, file.AiLines);
        Assert.Equal(1, file.HumanLines);
    }

    [Fact]
    public void FileNoSessionTouched_IsListedAsHuman()
    {
        var (p, b) = Repo();
        using var _ = p;
        new SessionBuilder(p, "sess-aaaa").Start().Prompt("ORD-12 retry").Edit("src/A.cs", "int retries = 5;").Test().Stop();
        File.WriteAllText(p.Path("src", "ByHand.cs"), "class ByHand { }\n");
        Commit(p, "work");

        var file = Build(p, b).Attribution.Single(f => f.Path == "src/ByHand.cs");
        Assert.Equal(0, file.AiLines);
        Assert.Equal(1, file.HumanLines);
    }

    [Fact]
    public void TamperedLog_FailsIntegrity_AndTheAudit()
    {
        var (p, b) = Repo();
        using var _ = p;
        new SessionBuilder(p, "sess-aaaa").Start().Prompt("ORD-12 retry").Edit("src/A.cs", "int retries = 5;").Test().Stop();
        Commit(p, "work");
        var log = Directory.GetFiles(p.Path(".blackbox", "sessions"), "*.jsonl").Single();
        File.WriteAllText(log, File.ReadAllText(log).Replace("ORD-12 retry", "ORD-12 retry, edited later"));

        var r = Build(p, b);

        Assert.False(r.IntegrityOk);
        Assert.False(r.Passed);
        Assert.False(Assert.Single(r.Chains).Ok);
    }

    [Fact]
    public void Json_HasSchemaNoteAndSections()
    {
        var (p, b) = Repo();
        using var _ = p;
        new SessionBuilder(p, "sess-aaaa").Start().Prompt("ORD-12 retry").Edit("src/A.cs", "int retries = 5;").Test().Stop();
        Commit(p, "work");

        var j = Audit.Json(Build(p, b), "9.9.9", new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero));

        Assert.Equal(1, j["schema"]!.GetValue<int>());
        Assert.Equal(Audit.Note, j["note"]!.GetValue<string>());
        Assert.Equal("9.9.9", j["bbx_version"]!.GetValue<string>());
        Assert.Equal("2026-12-18T09:00:00Z", j["generated"]!.GetValue<string>());
        Assert.True(j["passed"]!.GetValue<bool>());
        Assert.True(j["check"]!["passed"]!.GetValue<bool>());
        Assert.Equal("ORD-12", j["rtm"]!["requirements"]![0]!["id"]!.GetValue<string>());
        Assert.True(j["integrity"]!["ok"]!.GetValue<bool>());
        Assert.Equal(1, j["attribution"]![0]!["ai_lines"]!.GetValue<int>());
    }

    [Fact]
    public void Sha256Sums_ListsEachFile_InTheCoreutilsFormat()
    {
        var a = Encoding.UTF8.GetBytes("alpha");
        var sums = Audit.Sha256Sums([("b.txt", Encoding.UTF8.GetBytes("beta")), ("a.txt", a)]);
        Assert.Equal($"{HashChain.Sha256Hex(a)}  a.txt\n{HashChain.Sha256Hex(Encoding.UTF8.GetBytes("beta"))}  b.txt\n", sums);
    }
}
