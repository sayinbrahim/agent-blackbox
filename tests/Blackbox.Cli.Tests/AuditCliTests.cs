using System.Text.Json.Nodes;
using Blackbox.Cli;
using Blackbox.Core;
using Blackbox.Tests.Shared;

namespace Blackbox.Cli.Tests;

public class AuditCliTests
{
    private static (TempProject P, string Base) Repo()
    {
        var p = new TempProject();
        p.GitInit();
        Installer.Install(p.Root, false, false, null);
        File.WriteAllText(p.Path("README.md"), "demo\n");
        p.Git("add", "-A");
        p.Git("commit", "-q", "-m", "base");
        return (p, "HEAD~1"); // the base commit, once the test has committed its work
    }

    private static void Commit(TempProject p)
    {
        p.Git("add", "-A", "--", ".", ":!.blackbox");
        p.Git("commit", "-q", "-m", "work");
    }

    [Fact]
    public void WritesPackage_WithMatchingChecksums_AndEscapedHtml()
    {
        var (p, b) = Repo();
        using var _ = p;
        new SessionBuilder(p, "sess-aaaa").Start().Prompt("ORD-12 <script>").Edit("src/A.cs", "int retries = 5;").Test().Stop();
        Commit(p);
        var dir = p.Path("out");
        using var w = new StringWriter();

        var exit = Readers.Audit(p.Root, new CheckOptions(b), dir, w);

        Assert.Equal(0, exit);
        Assert.Equal(["SHA256SUMS", "audit.json", "index.html", "rtm.csv"], Directory.GetFiles(dir).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        foreach (var line in File.ReadAllLines(Path.Combine(dir, "SHA256SUMS")))
        {
            var parts = line.Split("  ");
            Assert.Equal(parts[0], HashChain.Sha256Hex(File.ReadAllBytes(Path.Combine(dir, parts[1]))));
        }
        Assert.Equal(3, File.ReadAllLines(Path.Combine(dir, "SHA256SUMS")).Length);
        var html = File.ReadAllText(Path.Combine(dir, "index.html"));
        Assert.Contains("ORD-12", html);
        Assert.Contains("src/A.cs", html);
        Assert.DoesNotContain("<script>", html);
        Assert.True(JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "audit.json")))!["passed"]!.GetValue<bool>());
        Assert.Contains("PASSED", w.ToString());
    }

    [Fact]
    public void TamperedLog_ExitsOne_AndStillWritesThePackage()
    {
        var (p, b) = Repo();
        using var _ = p;
        new SessionBuilder(p, "sess-aaaa").Start().Prompt("ORD-12 retry").Edit("src/A.cs", "int retries = 5;").Test().Stop();
        Commit(p);
        var log = Directory.GetFiles(p.Path(".blackbox", "sessions"), "*.jsonl").Single();
        File.WriteAllText(log, File.ReadAllText(log).Replace("ORD-12 retry", "ORD-12 changed"));
        var dir = p.Path("out");
        using var w = new StringWriter();

        Assert.Equal(1, Readers.Audit(p.Root, new CheckOptions(b), dir, w));
        Assert.Contains("BROKEN", File.ReadAllText(Path.Combine(dir, "index.html")));
    }

    [Fact]
    public void RefusesToWriteIntoANonEmptyFolderItDidNotCreate()
    {
        var (p, b) = Repo();
        using var _ = p;
        File.WriteAllText(p.Path("src.cs"), "class X { }\n");
        Commit(p);
        var dir = p.Path("out");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "mine.txt"), "keep");
        using var w = new StringWriter();

        var ex = Assert.Throws<InvalidOperationException>(() => Readers.Audit(p.Root, new CheckOptions(b), dir, w));
        Assert.Contains("other files", ex.Message);
        Assert.Equal("keep", File.ReadAllText(Path.Combine(dir, "mine.txt")));
    }
}
