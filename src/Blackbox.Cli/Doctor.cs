using System.Text.Json.Nodes;
using Blackbox.Core;

namespace Blackbox.Cli;

/// <summary>bbx doctor: checks that recording will actually work in this project and says what to fix.</summary>
public static class Doctor
{
    /// <returns>0 when nothing failed (warnings allowed), 1 otherwise.</returns>
    public static int Run(string dir, TextWriter output, Func<bool>? bbxOnPath = null)
    {
        bbxOnPath ??= Installer.OnPath;
        var failed = false;
        void Ok(string msg) => output.WriteLine("ok    " + msg);
        void Warn(string msg) => output.WriteLine("warn  " + msg);
        void Fail(string msg)
        {
            output.WriteLine("FAIL  " + msg);
            failed = true;
        }

        output.WriteLine($"bbx {Program.Version}");
        var root = HookRecorder.FindRoot(dir);
        if (root is null)
        {
            Fail("No .blackbox/ here or in any parent folder. Run 'bbx init' in your project.");
            return 1;
        }
        var blackbox = Path.Combine(root, HookRecorder.DirName);
        Ok($"Project: {root}");

        try
        {
            BlackboxConfig.Load(Path.Combine(blackbox, "config.json"));
            Ok(".blackbox/config.json is valid.");
        }
        catch (Exception ex)
        {
            Fail($".blackbox/config.json is invalid: {ex.Message}");
        }

        var found = false;
        foreach (var (agent, local) in new[] { (AgentAdapter.ClaudeCode, false), (AgentAdapter.ClaudeCode, true), ("codex", false), ("cursor", false), ("copilot", false) })
        {
            var path = Installer.ConfigPath(root, agent, local);
            if (!File.Exists(path))
            {
                continue;
            }
            var rel = Path.GetRelativePath(root, path).Replace('\\', '/');
            JsonObject? hooks;
            try
            {
                hooks = Installer.LoadSettings(path)["hooks"] as JsonObject;
            }
            catch (Exception ex)
            {
                Fail($"{rel} could not be read: {ex.Message}");
                continue;
            }
            // Claude Code and Codex group hooks under "hooks"; Cursor and Copilot list them flat.
            var commands = (hooks ?? new JsonObject())
                .SelectMany(e => (e.Value as JsonArray ?? []).SelectMany(entry => entry?["hooks"] is JsonArray grouped ? (IEnumerable<JsonNode?>)grouped : [entry])
                    .Where(h => Installer.IsOurs(h) && !Installer.IsGuard(h))
                    .Select(h => (Event: e.Key, Command: Installer.CommandOf(h)!)))
                .ToList();
            if (commands.Count == 0)
            {
                continue;
            }
            found = true;
            var expected = Installer.EventsFor(agent);
            var missing = expected.Where(evt => commands.All(c => c.Event != evt)).ToList();
            var summary = $"{rel}: {expected.Length - missing.Count}/{expected.Length} recording hooks";
            if (missing.Count == 0)
            {
                Ok(summary + ".");
            }
            else
            {
                Warn($"{summary}; missing {string.Join(", ", missing)}. Run 'bbx init{(agent == AgentAdapter.ClaudeCode ? "" : " --agent " + agent)}' to add them.");
            }

            foreach (var binary in commands.Select(c => Binary(c.Command)).Distinct())
            {
                if (binary is "bbx" or "bbx.exe")
                {
                    if (bbxOnPath())
                    {
                        Ok("'bbx' is on PATH.");
                    }
                    else
                    {
                        Fail($"{rel} runs 'bbx', but it is not on PATH, so the agent shows 'hook error' and nothing is recorded. Put bbx on PATH or run 'bbx init --local'.");
                    }
                }
                else if (File.Exists(binary))
                {
                    Ok($"{rel} runs {binary}.");
                }
                else
                {
                    Fail($"{rel} runs {binary}, which does not exist. Run 'bbx init --local' again with the bbx you use now.");
                }
            }
        }
        if (!found)
        {
            Fail("No bbx hooks in any agent config (.claude/, .codex/, .cursor/, .github/hooks/). Run 'bbx init'.");
        }

        var sessions = Directory.Exists(Path.Combine(blackbox, "sessions"))
            ? new DirectoryInfo(Path.Combine(blackbox, "sessions")).GetFiles("*.jsonl")
            : [];
        if (sessions.Length == 0)
        {
            Warn("No session recorded yet. Start your agent in this project, then run 'bbx timeline'.");
        }
        else
        {
            var last = sessions.Max(f => f.LastWriteTime);
            Ok($"{sessions.Length} session(s) recorded; last event {last:yyyy-MM-dd HH:mm}.");
        }

        var errorsLog = Path.Combine(blackbox, "errors.log");
        // Each entry starts with an ISO timestamp line (HookRecorder.LogError); the stack trace lines under it are skipped.
        var errors = File.Exists(errorsLog) ? File.ReadAllLines(errorsLog).Where(l => l.Length > 11 && char.IsAsciiDigit(l[0]) && l[4] == '-' && l[10] == 'T').ToList() : [];
        if (errors.Count > 0)
        {
            var lastError = errors[^1].Length > 300 ? errors[^1][..300] + "..." : errors[^1];
            Warn($".blackbox/errors.log has {errors.Count} error(s) from hooks. Last: {lastError}");
        }
        else
        {
            Ok("No hook errors logged.");
        }

        output.WriteLine(failed ? "Some checks failed; recording may not work until they are fixed." : "Recording should work. Run 'bbx verify' to check the hash chains.");
        return failed ? 1 : 0;
    }

    /// <summary>The program a hook command runs: a quoted absolute path (optionally after PowerShell's '&amp;') or the first word.</summary>
    private static string Binary(string command)
    {
        var c = command.TrimStart('&', ' ');
        return c.StartsWith('"') ? c[1..c.IndexOf('"', 1)] : c.Split(' ', 2)[0];
    }
}
