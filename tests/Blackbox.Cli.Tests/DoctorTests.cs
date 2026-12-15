using System.Text.Json.Nodes;
using Blackbox.Cli;
using Blackbox.Tests.Shared;

namespace Blackbox.Cli.Tests;

public class DoctorTests
{
    private static (int Exit, string Output) Run(TempProject p, bool onPath = true)
    {
        using var w = new StringWriter();
        var exit = Doctor.Run(p.Root, w, () => onPath);
        return (exit, w.ToString());
    }

    [Fact]
    public void NotInitialized_Fails_AndSaysToRunInit()
    {
        using var p = new TempProject();
        var (exit, output) = Run(p);
        Assert.Equal(1, exit);
        Assert.Contains("FAIL", output);
        Assert.Contains("bbx init", output);
    }

    [Fact]
    public void FreshInstall_Passes_WithNoSessionYetWarning()
    {
        using var p = new TempProject();
        Installer.Install(p.Root, false, false, null);
        var (exit, output) = Run(p);
        Assert.Equal(0, exit);
        Assert.Contains("7/7", output);
        Assert.Contains("No session recorded yet", output);
        Assert.DoesNotContain("FAIL", output);
    }

    [Fact]
    public void BbxNotOnPath_Fails()
    {
        using var p = new TempProject();
        Installer.Install(p.Root, false, false, null);
        var (exit, output) = Run(p, onPath: false);
        Assert.Equal(1, exit);
        Assert.Contains("not on PATH", output);
    }

    [Fact]
    public void LocalInstall_WithMissingBinary_Fails()
    {
        using var p = new TempProject();
        var missing = p.Path("gone", "bbx.exe");
        Installer.Install(p.Root, true, false, missing);
        var (exit, output) = Run(p, onPath: false);
        Assert.Equal(1, exit);
        Assert.Contains(missing.Replace('\\', '/'), output);
    }

    [Fact]
    public void LocalInstall_WithExistingBinary_DoesNotNeedPath()
    {
        using var p = new TempProject();
        var bin = p.Path("bbx.exe");
        File.WriteAllText(bin, "");
        Installer.Install(p.Root, true, false, bin);
        var (exit, output) = Run(p, onPath: false);
        Assert.Equal(0, exit);
        Assert.DoesNotContain("FAIL", output);
    }

    [Fact]
    public void MissingClaudeEvent_Warns_WithItsName()
    {
        using var p = new TempProject();
        Installer.Install(p.Root, false, false, null);
        var path = p.Path(".claude", "settings.json");
        var settings = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        settings["hooks"]!.AsObject().Remove("Stop");
        File.WriteAllText(path, settings.ToJsonString());
        var (exit, output) = Run(p);
        Assert.Equal(0, exit);
        Assert.Contains("6/7", output);
        Assert.Contains("Stop", output);
    }

    [Fact]
    public void OtherAgent_IsDetected()
    {
        using var p = new TempProject();
        Installer.Install(p.Root, false, false, null, agent: "cursor");
        var (exit, output) = Run(p);
        Assert.Equal(0, exit);
        Assert.Contains(".cursor/hooks.json", output);
    }

    [Fact]
    public void InvalidConfig_Fails()
    {
        using var p = new TempProject();
        Installer.Install(p.Root, false, false, null);
        File.WriteAllText(p.Path(".blackbox", "config.json"), "{ not json");
        var (exit, output) = Run(p);
        Assert.Equal(1, exit);
        Assert.Contains("config.json", output);
    }

    [Fact]
    public void ErrorsLog_Warns_WithCountAndLastLine()
    {
        using var p = new TempProject();
        Installer.Install(p.Root, false, false, null);
        // The format HookRecorder.LogError writes: a timestamped line, then the stack trace.
        File.WriteAllText(p.Path(".blackbox", "errors.log"),
            "2026-12-01T10:00:00.0000000Z IOException: first problem\n   at A.B()\n   at C.D()\n" +
            "2026-12-02T10:00:00.0000000Z JsonException: last problem\n   at E.F()\n");
        var (exit, output) = Run(p);
        Assert.Equal(0, exit);
        Assert.Contains("2 error(s)", output);
        Assert.Contains("2026-12-02T10:00:00", output);
        Assert.Contains("JsonException: last problem", output);
        Assert.DoesNotContain("E.F()", output);
    }

    [Fact]
    public void RecordedSession_ShowsLastEvent()
    {
        using var p = new TempProject();
        Installer.Install(p.Root, false, false, null);
        File.WriteAllText(p.Path(".blackbox", "sessions", "abc.jsonl"), "{}\n");
        var (exit, output) = Run(p);
        Assert.Equal(0, exit);
        Assert.Contains("1 session(s)", output);
        Assert.DoesNotContain("No session recorded yet", output);
    }
}
