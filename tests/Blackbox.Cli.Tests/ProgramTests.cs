using System.Text.Json.Nodes;
using Blackbox.Cli;
using Blackbox.Core;
using Blackbox.Tests.Shared;

namespace Blackbox.Cli.Tests;

// Tests that swap Console.Out must not run in parallel with each other.
[CollectionDefinition("console", DisableParallelization = true)]
public class ConsoleCollection;

[Collection("console")]
public class HookEndToEndTests
{
    private static readonly string[] Session =
    [
        "SessionStart.json", "UserPromptSubmit.json", "PreToolUse.edit.json", "PostToolUse.edit.json",
        "PostToolUse.read.json", "PostToolUseFailure.bash.json", "PostToolUse.bash-test.json", "Stop.json", "SessionEnd.json",
    ];

    private static (int Exit, string Stdout, string Stderr) Capture(Func<int> run)
    {
        var (o, e) = (Console.Out, Console.Error);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        Console.SetOut(stdout);
        Console.SetError(stderr);
        try
        {
            return (run(), stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Console.SetOut(o);
            Console.SetError(e);
        }
    }

    private static int Hook(TempProject p, string fixture) =>
        Program.RunHook("", new StringReader(Fixtures.Load(fixture, p.Root)), p.Root);

    [Fact]
    public void FullSession_IsRecorded_Redacted_AndVerifies()
    {
        using var p = new TempProject();
        Installer.Install(p.Root, local: false, makePrivate: false, processPath: null);
        Directory.CreateDirectory(p.Path("src"));
        File.WriteAllText(p.Path("src", "sample.txt"), "line one\nline two changed\nline three\n");

        foreach (var f in Session)
        {
            var (exit, stdout, stderr) = Capture(() => Hook(p, f));
            Assert.Equal(0, exit);
            Assert.Equal("", stdout);
            Assert.Equal("", stderr);
        }

        var file = Assert.Single(Directory.GetFiles(p.Path(".blackbox", "sessions")));
        var lines = File.ReadAllLines(file);
        Assert.Equal(Session.Length, lines.Length);
        Assert.False(File.Exists(p.Path(".blackbox", "errors.log")), File.Exists(p.Path(".blackbox", "errors.log")) ? File.ReadAllText(p.Path(".blackbox", "errors.log")) : "");

        var text = File.ReadAllText(file);
        Assert.DoesNotContain("ghp_abcdefghijklmnopqrstuvwxyz0123456789", text);
        Assert.Contains("[REDACTED:github_token]", text);

        var kinds = lines.Select(l => JsonNode.Parse(l)!["kind"]?.GetValue<string>() ?? "-");
        Assert.Equal(["SessionStarted", "PromptSubmitted", "-", "FileModified", "FileRead", "CommandExecuted", "TestCompleted", "AgentStopped", "SessionEnded"], kinds);
        Assert.All(lines.Skip(2), l => Assert.Equal(1, JsonNode.Parse(l)!["prompt_seq"]!.GetValue<int>()));

        var (code, output, _) = Capture(() => Program.Verify(p.Root));
        Assert.Equal(0, code);
        Assert.Contains("OK    c30ed484-a50f-4968-bf3b-ee3c762f98b0  (9 records)", output);
    }

    [Fact]
    public void Verify_ReportsTampering_WithExitCode1()
    {
        using var p = new TempProject();
        Installer.Install(p.Root, false, false, null);
        foreach (var f in Session.Take(4))
        {
            Hook(p, f);
        }
        var file = Directory.GetFiles(p.Path(".blackbox", "sessions"))[0];
        var lines = File.ReadAllLines(file);
        lines[1] = lines[1].Replace("Add retry logic", "Add NO logic");
        File.WriteAllLines(file, lines);

        var (code, output, _) = Capture(() => Program.Verify(p.Root));
        Assert.Equal(1, code);
        Assert.Contains("FAIL  Session c30ed484-a50f-4968-bf3b-ee3c762f98b0: tampered at seq 1 (hash mismatch)", output);
    }

    [Fact]
    public void NotInitialized_WritesNothing_ExitsZero()
    {
        using var p = new TempProject();
        Assert.Equal(0, Hook(p, "SessionStart.json"));
        Assert.Empty(Directory.GetFileSystemEntries(p.Root));
    }

    [Fact]
    public void GarbageInput_ExitsZero_LogsError()
    {
        using var p = new TempProject();
        Installer.Install(p.Root, false, false, null);
        var (exit, stdout, stderr) = Capture(() => Program.RunHook("PostToolUse", new StringReader("{not json"), p.Root));
        Assert.Equal(0, exit);
        Assert.Equal("", stdout + stderr);
        Assert.Contains("Json", File.ReadAllText(p.Path(".blackbox", "errors.log")));
    }

    [Fact]
    public void BrokenConfig_ExitsZero_RecordsNothing()
    {
        using var p = new TempProject();
        Installer.Install(p.Root, false, false, null);
        File.WriteAllText(p.Path(".blackbox", "config.json"), """{"record_prompts":"maybe"}""");
        Assert.Equal(0, Hook(p, "UserPromptSubmit.json"));
        Assert.Empty(Directory.GetFiles(p.Path(".blackbox", "sessions")));
        Assert.Contains("record_prompts", File.ReadAllText(p.Path(".blackbox", "errors.log")));
    }
}

public class InstallerTests
{
    private static JsonObject Settings(TempProject p, string name = "settings.json") =>
        (JsonObject)JsonNode.Parse(File.ReadAllText(p.Path(".claude", name)))!;

    [Fact]
    public void FreshInstall_CreatesBlackboxAndAllHooks()
    {
        using var p = new TempProject();
        Installer.Install(p.Root, false, false, null);

        Assert.True(File.Exists(p.Path(".blackbox", "config.json")));
        Assert.Equal("errors.log\n.lock\nstate/\nsessions/\n", File.ReadAllText(p.Path(".blackbox", ".gitignore"))); // new installs keep raw logs local

        // an existing install (config.json already there) keeps committing its raw logs
        using var old = new TempProject();
        Directory.CreateDirectory(old.Path(".blackbox"));
        File.WriteAllText(old.Path(".blackbox", "config.json"), "{}");
        Installer.Install(old.Root, local: false, makePrivate: false, processPath: null);
        Assert.Equal("errors.log\n.lock\nstate/\n", File.ReadAllText(old.Path(".blackbox", ".gitignore")));
        var hooks = Settings(p)["hooks"]!.AsObject();
        Assert.Equal(Installer.Events, hooks.Select(h => h.Key));
        Assert.Equal("bbx hook PostToolUse", hooks["PostToolUse"]![0]!["hooks"]![0]!["command"]!.GetValue<string>());
        Assert.Equal("*", hooks["PostToolUse"]![0]!["matcher"]!.GetValue<string>());
        Assert.Null(hooks["UserPromptSubmit"]![0]!["matcher"]);
        Assert.Equal(5, hooks["Stop"]![0]!["hooks"]![0]!["timeout"]!.GetValue<int>());
    }

    [Fact]
    public void Install_PreservesExistingSettings_AndBacksUp()
    {
        using var p = new TempProject();
        Directory.CreateDirectory(p.Path(".claude"));
        var original = """
            {
              // user comment
              "model": "opus",
              "permissions": { "allow": ["Bash(git status)"] },
              "hooks": {
                "PostToolUse": [ { "matcher": "Edit", "hooks": [ { "type": "command", "command": "prettier --write" } ] } ]
              }
            }
            """;
        File.WriteAllText(p.Path(".claude", "settings.json"), original);

        Installer.Install(p.Root, false, false, null);

        var s = Settings(p);
        Assert.Equal("opus", s["model"]!.GetValue<string>());
        Assert.Equal("Bash(git status)", s["permissions"]!["allow"]![0]!.GetValue<string>());
        var post = s["hooks"]!["PostToolUse"]!.AsArray();
        Assert.Equal(2, post.Count);
        Assert.Equal("prettier --write", post[0]!["hooks"]![0]!["command"]!.GetValue<string>());
        Assert.Equal(original, File.ReadAllText(p.Path(".claude", "settings.json.bbx-backup")));
    }

    [Fact]
    public void Install_IsIdempotent()
    {
        using var p = new TempProject();
        Installer.Install(p.Root, false, false, null);
        var first = File.ReadAllText(p.Path(".claude", "settings.json"));
        var log = Installer.Install(p.Root, false, false, null);
        Assert.Equal(first, File.ReadAllText(p.Path(".claude", "settings.json")));
        Assert.Contains(log, m => m.Contains("Nothing changed"));
    }

    [Fact]
    public void Uninstall_RemovesOnlyBbxHooks()
    {
        using var p = new TempProject();
        Directory.CreateDirectory(p.Path(".claude"));
        File.WriteAllText(p.Path(".claude", "settings.json"), """{"hooks":{"Stop":[{"hooks":[{"type":"command","command":"notify-send done"}]}]}}""");
        Installer.Install(p.Root, false, false, null);
        Installer.Install(p.Root, true, false, @"C:\tools\bbx.exe");

        Installer.Uninstall(p.Root);

        var hooks = Settings(p)["hooks"]!.AsObject();
        Assert.Equal(["Stop"], hooks.Select(h => h.Key));
        Assert.Equal("notify-send done", hooks["Stop"]![0]!["hooks"]![0]!["command"]!.GetValue<string>());
        Assert.Null(Settings(p, "settings.local.json")["hooks"]);
        Assert.True(Directory.Exists(p.Path(".blackbox")));
    }

    [Fact]
    public void Local_UsesAbsolutePath_AndIgnoresLocalSettings()
    {
        using var p = new TempProject();
        Installer.Install(p.Root, true, false, @"C:\Users\me\tools\bbx.exe");
        var cmd = Settings(p, "settings.local.json")["hooks"]!["SessionStart"]![0]!["hooks"]![0]!["command"]!.GetValue<string>();
        Assert.Equal("\"C:/Users/me/tools/bbx.exe\" hook SessionStart", cmd);
        Assert.True(Installer.IsOurs(new JsonObject { ["command"] = cmd }));
        Assert.False(File.Exists(p.Path(".claude", "settings.json")));
        Assert.Contains(".claude/settings.local.json", File.ReadAllLines(p.Path(".gitignore")));
    }

    [Fact]
    public void Private_AddsBlackboxToGitignore_Once()
    {
        using var p = new TempProject();
        File.WriteAllText(p.Path(".gitignore"), "bin/");
        Installer.Install(p.Root, false, true, null);
        Installer.Install(p.Root, false, true, null);
        Assert.Equal(["bin/", "/.blackbox/"], File.ReadAllLines(p.Path(".gitignore")));
    }

    [Theory]
    [InlineData("bbx hook PostToolUse", true)]
    [InlineData("\"C:/x y/bbx.exe\" hook Stop", true)]
    [InlineData("/usr/local/bin/bbx hook SessionEnd", true)]
    [InlineData("prettier --write", false)]
    [InlineData("bbx report latest", false)]
    public void IsOurs(string command, bool expected) =>
        Assert.Equal(expected, Installer.IsOurs(new JsonObject { ["command"] = command }));
}

public class GuardEndToEndTests
{
    private static string Input(string root, string command) => new JsonObject
    {
        ["session_id"] = "s1",
        ["hook_event_name"] = "PreToolUse",
        ["cwd"] = root,
        ["tool_name"] = "Bash",
        ["tool_input"] = new JsonObject { ["command"] = command },
        ["tool_use_id"] = "toolu_1",
    }.ToJsonString();

    private static (int Exit, string Stderr) Run(string root, string stdin)
    {
        using var err = new StringWriter();
        return (Program.RunGuard(new StringReader(stdin), err, root), err.ToString());
    }

    [Fact]
    public void Blocks_WithExit2_AndReasonOnStderr_AndRecordsIt()
    {
        using var p = new TempProject();
        Installer.Install(p.Root, false, false, null, guard: true);

        var (exit, stderr) = Run(p.Root, Input(p.Root, "git push --force origin main"));

        Assert.Equal(2, exit);
        Assert.Contains("bbx guard blocked this Bash call (rule 'force-push'", stderr);
        var record = JsonNode.Parse(File.ReadAllLines(Directory.GetFiles(p.Path(".blackbox", "sessions")).Single()).Single())!;
        Assert.Equal("ToolBlocked", record["kind"]!.GetValue<string>());
        Assert.False(File.Exists(p.Path(".blackbox", "errors.log")));
    }

    [Fact]
    public void Allows_OrdinaryCommands_Silently()
    {
        using var p = new TempProject();
        Installer.Install(p.Root, false, false, null, guard: true);
        Assert.Equal((0, ""), Run(p.Root, Input(p.Root, "git push origin main")));
        Assert.Empty(Directory.GetFiles(p.Path(".blackbox", "sessions")));
    }

    [Theory]
    [InlineData("""{ "guard": { "rules": [ { "id": "x", "command": "(" } ] } }""")]
    [InlineData("not json")]
    public void BrokenConfig_AllowsTheCall_AndLogs(string config)
    {
        using var p = new TempProject();
        Installer.Install(p.Root, false, false, null, guard: true);
        File.WriteAllText(p.Path(".blackbox", "config.json"), config);

        Assert.Equal((0, ""), Run(p.Root, Input(p.Root, "git push --force")));
        Assert.True(File.Exists(p.Path(".blackbox", "errors.log")));
    }

    [Fact]
    public void BadInput_OrNoBlackbox_AllowsTheCall()
    {
        using var p = new TempProject();
        Assert.Equal((0, ""), Run(p.Root, Input(p.Root, "git push --force")));

        // Bad input in a project without .blackbox/ would log to the current directory's, which in a test run is this repo's.
        using var q = new TempProject();
        Installer.Install(q.Root, false, false, null, guard: true);
        Assert.Equal((0, ""), Run(q.Root, "{ broken"));
        Assert.Contains("JsonReaderException", File.ReadAllText(q.Path(".blackbox", "errors.log")));
    }

    [Fact]
    public void Install_AddsGuardOnce_KeepsRecorder_AndUninstallRemovesBoth()
    {
        using var p = new TempProject();
        Installer.Install(p.Root, false, false, null);
        Installer.Install(p.Root, false, false, null, guard: true);
        Installer.Install(p.Root, false, false, null, guard: true);

        var pre = JsonNode.Parse(File.ReadAllText(p.Path(".claude", "settings.json")))!["hooks"]!["PreToolUse"]!.AsArray();
        Assert.Equal(2, pre.Count);
        Assert.Equal("bbx hook PreToolUse", pre[0]!["hooks"]![0]!["command"]!.GetValue<string>());
        Assert.Equal("bbx guard", pre[1]!["hooks"]![0]!["command"]!.GetValue<string>());
        Assert.Equal(Installer.GuardMatcher, pre[1]!["matcher"]!.GetValue<string>());

        // guard first, recorder later: the recorder still gets installed
        using var q = new TempProject();
        Installer.Install(q.Root, false, false, null, guard: true);
        var pre2 = JsonNode.Parse(File.ReadAllText(q.Path(".claude", "settings.json")))!["hooks"]!["PreToolUse"]!.AsArray();
        Assert.Equal(2, pre2.Count);

        Installer.Uninstall(p.Root);
        Assert.Null(JsonNode.Parse(File.ReadAllText(p.Path(".claude", "settings.json")))!["hooks"]);
    }
}

public class AgentInstallTests
{
    private static JsonObject Read(TempProject p, params string[] path) => JsonNode.Parse(File.ReadAllText(p.Path(path)))!.AsObject();

    [Fact]
    public void Codex_WritesCodexHooks_OnceWithGuard()
    {
        using var p = new TempProject();
        Installer.Install(p.Root, false, false, null, guard: true, agent: "codex");
        Installer.Install(p.Root, false, false, null, guard: true, agent: "codex");

        var hooks = Read(p, ".codex", "hooks.json")["hooks"]!.AsObject();
        Assert.Equal(["SessionStart", "UserPromptSubmit", "PreToolUse", "PostToolUse", "Stop", "SessionEnd"], hooks.Select(h => h.Key));
        Assert.Equal("bbx hook PostToolUse --agent codex", hooks["PostToolUse"]![0]!["hooks"]![0]!["command"]!.GetValue<string>());
        var pre = hooks["PreToolUse"]!.AsArray();
        Assert.Equal(2, pre.Count);
        Assert.Equal(("^(Bash|apply_patch)$", "bbx guard --agent codex"), (pre[1]!["matcher"]!.GetValue<string>(), pre[1]!["hooks"]![0]!["command"]!.GetValue<string>()));
        Assert.False(File.Exists(p.Path(".claude", "settings.json")));
    }

    [Fact]
    public void Cursor_WritesFlatEntries_AndKeepsUserHooks()
    {
        using var p = new TempProject();
        Directory.CreateDirectory(p.Path(".cursor"));
        File.WriteAllText(p.Path(".cursor", "hooks.json"), """{ "version": 1, "hooks": { "afterFileEdit": [ { "command": "./format.sh" } ] } }""");

        Installer.Install(p.Root, false, false, null, guard: true, agent: "cursor");

        var config = Read(p, ".cursor", "hooks.json");
        Assert.Equal(1, config["version"]!.GetValue<int>());
        var edit = config["hooks"]!["afterFileEdit"]!.AsArray();
        Assert.Equal(["./format.sh", "bbx hook afterFileEdit --agent cursor"], edit.Select(e => e!["command"]!.GetValue<string>()));
        Assert.Equal("bbx guard --agent cursor", config["hooks"]!["beforeShellExecution"]![0]!["command"]!.GetValue<string>());
        Assert.Equal("Write|Delete", config["hooks"]!["preToolUse"]![0]!["matcher"]!.GetValue<string>());
        Assert.True(File.Exists(p.Path(".cursor", "hooks.json.bbx-backup")));

        Installer.Uninstall(p.Root);
        var after = Read(p, ".cursor", "hooks.json")["hooks"]!.AsObject();
        Assert.Equal(["afterFileEdit"], after.Select(h => h.Key));
        Assert.Equal("./format.sh", after["afterFileEdit"]![0]!["command"]!.GetValue<string>());
    }

    [Fact]
    public void Copilot_WritesRepositoryHookFile()
    {
        using var p = new TempProject();
        Installer.Install(p.Root, false, false, null, agent: "copilot");

        var config = Read(p, ".github", "hooks", "agent-blackbox.json");
        Assert.Equal(1, config["version"]!.GetValue<int>());
        var start = config["hooks"]!["SessionStart"]![0]!;
        Assert.Equal(("command", "bbx hook SessionStart --agent copilot", "bbx hook SessionStart --agent copilot", 5),
            (start["type"]!.GetValue<string>(), start["bash"]!.GetValue<string>(), start["powershell"]!.GetValue<string>(), start["timeoutSec"]!.GetValue<int>()));

        Installer.Uninstall(p.Root);
        Assert.Null(Read(p, ".github", "hooks", "agent-blackbox.json")["hooks"]);
    }

    [Fact]
    public void UnknownAgent_IsAnError() =>
        Assert.Throws<InvalidOperationException>(() => Installer.Install(new TempProject().Root, false, false, null, agent: "vim"));
}

public class AgentHookTests
{
    private static (int Exit, string Stdout, string Stderr) Guard(string root, string agent, JsonObject input)
    {
        using var err = new StringWriter();
        using var outw = new StringWriter();
        var exit = Program.RunGuard(new StringReader(input.ToJsonString()), err, root, agent, outw);
        return (exit, outw.ToString().Trim(), err.ToString());
    }

    [Fact]
    public void Cursor_Guard_AlwaysAnswersOnStdout()
    {
        using var p = new TempProject();
        Installer.Install(p.Root, false, false, null, guard: true, agent: "cursor");
        JsonObject Shell(string cmd) => new() { ["conversation_id"] = "c1", ["hook_event_name"] = "beforeShellExecution", ["command"] = cmd, ["cwd"] = p.Root, ["workspace_roots"] = new JsonArray(p.Root) };

        Assert.Equal((0, """{"permission":"allow"}""", ""), Guard(p.Root, "cursor", Shell("git status")));

        var (exit, stdout, stderr) = Guard(p.Root, "cursor", Shell("git push --force"));
        Assert.Equal(2, exit);
        var decision = JsonNode.Parse(stdout)!;
        Assert.Equal("deny", decision["permission"]!.GetValue<string>());
        Assert.Contains("force-push", decision["agent_message"]!.GetValue<string>());
        Assert.Contains("force-push", stderr);

        // broken input still answers allow, so Cursor never blocks on a guard failure
        using var err = new StringWriter();
        using var outw = new StringWriter();
        Assert.Equal(0, Program.RunGuard(new StringReader("{ broken"), err, p.Root, "cursor", outw));
        Assert.Equal("""{"permission":"allow"}""", outw.ToString().Trim());
    }

    [Fact]
    public void Copilot_Guard_DeniesWithReason_AndStaysSilentOnAllow()
    {
        using var p = new TempProject();
        Installer.Install(p.Root, false, false, null, guard: true, agent: "copilot");
        JsonObject Pre(string cmd) => new() { ["hook_event_name"] = "PreToolUse", ["session_id"] = "cp", ["cwd"] = p.Root, ["tool_name"] = "bash", ["tool_input"] = new JsonObject { ["command"] = cmd } };

        Assert.Equal((0, "", ""), Guard(p.Root, "copilot", Pre("ls")));
        var (exit, stdout, _) = Guard(p.Root, "copilot", Pre("rm -rf src/Migrations"));
        Assert.Equal(2, exit);
        Assert.Equal("deny", JsonNode.Parse(stdout)!["permissionDecision"]!.GetValue<string>());
    }

    [Fact]
    public void Cursor_Recorder_RecordsEditsSilently()
    {
        using var p = new TempProject();
        Installer.Install(p.Root, false, false, null, agent: "cursor");
        Directory.CreateDirectory(p.Path("src"));
        File.WriteAllText(p.Path("src", "a.cs"), "int x = 1;\n");
        var edit = new JsonObject
        {
            ["conversation_id"] = "c1", ["hook_event_name"] = "afterFileEdit", ["workspace_roots"] = new JsonArray(p.Root),
            ["file_path"] = p.Path("src", "a.cs"), ["edits"] = new JsonArray(new JsonObject { ["old_string"] = "", ["new_string"] = "int x = 1;" }),
        };
        Assert.Equal(0, Program.RunHook("afterFileEdit", new StringReader(edit.ToJsonString()), p.Root, "cursor"));

        var record = JsonNode.Parse(File.ReadAllLines(Directory.GetFiles(p.Path(".blackbox", "sessions")).Single()).Single())!;
        Assert.Equal(("FileModified", "src/a.cs", "afterFileEdit"), (record["kind"]!.GetValue<string>(), record["data"]!["file"]!.GetValue<string>(), record["data"]!["agent_tool"]!.GetValue<string>()));
        Assert.False(File.Exists(p.Path(".blackbox", "errors.log")));
    }
}

[Collection("console")]
public class StopGateEndToEndTests
{
    private static readonly string[] AllEvents =
    [
        "SessionStart.json", "UserPromptSubmit.json", "PreToolUse.edit.json", "PostToolUse.edit.json",
        "PostToolUse.read.json", "PostToolUseFailure.bash.json", "PostToolUse.bash-test.json", "Stop.json", "SessionEnd.json",
    ];

    private static string Hook(TempProject p, string fixture)
    {
        using var stdout = new StringWriter();
        Assert.Equal(0, Program.RunHook("", new StringReader(Fixtures.Load(fixture, p.Root)), p.Root, stdout: () => stdout));
        return stdout.ToString();
    }

    private static TempProject Project(bool guard)
    {
        var p = new TempProject();
        Installer.Install(p.Root, false, false, null, guard: guard);
        Directory.CreateDirectory(p.Path("src"));
        File.WriteAllText(p.Path("src", "sample.txt"), "line one\nline two changed\nline three\n");
        return p;
    }

    [Fact]
    public void GuardOff_NoEventWritesToStdout()
    {
        using var p = Project(guard: false);
        foreach (var f in AllEvents.Concat(["PostToolUse.edit.json", "Stop.json"]))
        {
            Assert.Equal("", Hook(p, f));
        }
    }

    [Fact]
    public void GuardOn_OnlyStopSpeaks_AndOnlyWhenStale()
    {
        using var p = Project(guard: true);
        foreach (var f in AllEvents)
        {
            Assert.Equal("", Hook(p, f)); // the test ran after the edit: VERIFIED, so Stop is silent too
        }
        foreach (var f in new[] { "UserPromptSubmit.json", "PreToolUse.edit.json", "PostToolUse.edit.json" })
        {
            Assert.Equal("", Hook(p, f));
        }

        var stdout = Hook(p, "Stop.json");
        var line = Assert.Single(stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        var json = JsonNode.Parse(line)!;
        Assert.Equal("block", json["decision"]!.GetValue<string>());
        Assert.StartsWith("bbx: verification is STALE. src/sample.txt changed at", json["reason"]!.GetValue<string>());
        Assert.False(File.Exists(p.Path(".blackbox", "errors.log")));

        var (code, output, _) = Capture(() => Program.Verify(p.Root));
        Assert.Equal(0, code);
        Assert.Contains("verified", output);
    }

    [Fact]
    public void KillSwitch_SilencesTheGate()
    {
        using var p = Project(guard: true);
        foreach (var f in new[] { "SessionStart.json", "UserPromptSubmit.json", "PostToolUse.bash-test.json", "PostToolUse.edit.json" })
        {
            Hook(p, f);
        }
        Environment.SetEnvironmentVariable("BBX_GUARD", "off");
        try
        {
            Assert.Equal("", Hook(p, "Stop.json"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("BBX_GUARD", null);
        }
        Assert.Contains("\"decision\":\"block\"", Hook(p, "Stop.json"));
    }

    [Fact]
    public void BrokenLogOrConfig_IsSilent_AndLogged()
    {
        using var p = Project(guard: true);
        foreach (var f in new[] { "SessionStart.json", "UserPromptSubmit.json", "PostToolUse.bash-test.json", "PostToolUse.edit.json" })
        {
            Hook(p, f);
        }
        var log = Directory.GetFiles(p.Path(".blackbox", "sessions")).Single();
        File.AppendAllText(log, "{ not a record\n");
        Directory.Delete(p.Path(".blackbox", "state"), recursive: true);
        Assert.Equal("", Hook(p, "Stop.json"));
        Assert.True(File.Exists(p.Path(".blackbox", "errors.log")));

        using var q = Project(guard: true);
        File.WriteAllText(q.Path(".blackbox", "config.json"), "{ broken");
        Assert.Equal("", Hook(q, "Stop.json"));
        Assert.True(File.Exists(q.Path(".blackbox", "errors.log")));
    }

    [Fact]
    public void InitGuard_TurnsOnTheGate_KeepsUserConfig_AndPlainInitShowsATip()
    {
        using var p = new TempProject();
        var plain = Installer.Install(p.Root, false, false, null);
        Assert.Contains(plain, l => l.StartsWith("Tip: run \"bbx init --guard\"", StringComparison.Ordinal));

        var config = JsonNode.Parse(File.ReadAllText(p.Path(".blackbox", "config.json")))!.AsObject();
        config["record_prompts"] = "hash";
        File.WriteAllText(p.Path(".blackbox", "config.json"), config.ToJsonString());
        Installer.Install(p.Root, false, false, null, guard: true);

        var after = JsonNode.Parse(File.ReadAllText(p.Path(".blackbox", "config.json")))!;
        Assert.Equal(("block", "hash"), (after["guard"]!["stop_gate"]!.GetValue<string>(), after["record_prompts"]!.GetValue<string>()));
        Assert.DoesNotContain(Installer.Install(p.Root, false, false, null), l => l.StartsWith("Tip:", StringComparison.Ordinal));

        // an install from before 0.4 gets state/ ignored once, without touching its other lines
        File.WriteAllText(p.Path(".blackbox", ".gitignore"), "errors.log\n.lock\nmine\n");
        Installer.Install(p.Root, false, false, null);
        Installer.Install(p.Root, false, false, null);
        Assert.Equal("errors.log\n.lock\nmine\nstate/\n", File.ReadAllText(p.Path(".blackbox", ".gitignore")));
    }

    private static (int Exit, string Stdout, string Stderr) Capture(Func<int> run)
    {
        var (o, e) = (Console.Out, Console.Error);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        Console.SetOut(stdout);
        Console.SetError(stderr);
        try
        {
            return (run(), stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Console.SetOut(o);
            Console.SetError(e);
        }
    }
}
