using System.Globalization;
using System.Text.Json.Nodes;

namespace Blackbox.Core;

public enum GateAction { None, Warn, Block, GaveUp }

/// <param name="Mode">off, warn or block. Anything else is off: a typo must not stop the agent.</param>
public sealed record GateSettings(string Mode, bool OnUnverified, int MaxBlocks)
{
    public static GateSettings From(BlackboxConfig config)
    {
        var g = config.Guard as JsonObject;
        var mode = g.S("stop_gate") is "warn" or "block" ? g.S("stop_gate")! : "off";
        var max = g.I("max_blocks_per_change") is int m && m > 0 ? m : 2;
        return new(mode, g.B("stop_gate_on_unverified") == true, max);
    }
}

public sealed record GateDecision(GateAction Action, VerificationState State, string? Reason, int BlockNo, int MaxBlocks);

/// <summary>
/// The Stop gate: when the agent says it is done but the recorded evidence is STALE or FAILED, bbx tells it to run the tests.
/// It does not run tests itself; it reads the evidence. Off by default, fail-open, and the agent can always explain instead.
/// </summary>
public static class StopGate
{
    /// <summary>The decision table. Pure: no I/O.</summary>
    public static GateDecision Decide(Freshness f, bool sourceChanged, int blocksSincePass, GateSettings s, string reason)
    {
        var candidate = f.State is VerificationState.Stale or VerificationState.Failed
            || (f.State == VerificationState.Unverified && s.OnUnverified && sourceChanged);
        if (s.Mode == "off" || !candidate)
        {
            return new(GateAction.None, f.State, null, 0, s.MaxBlocks);
        }
        if (s.Mode == "warn")
        {
            return new(GateAction.Warn, f.State, reason, 0, s.MaxBlocks);
        }
        return blocksSincePass >= s.MaxBlocks
            ? new(GateAction.GaveUp, f.State, reason, blocksSincePass, s.MaxBlocks)
            : new(GateAction.Block, f.State, reason, blocksSincePass + 1, s.MaxBlocks);
    }

    /// <summary>
    /// Decides for a session that just stopped and records the decision (GuardBlocked, GuardWarned or GuardGaveUp).
    /// Null when the gate is off or the session has no log. Throws on errors; the caller stays silent then.
    /// </summary>
    public static GateDecision? Run(string root, string session, BlackboxConfig config, string bbxVersion, DateTimeOffset now, bool canBlock = true)
    {
        var settings = GateSettings.From(config);
        if (settings.Mode == "off")
        {
            return null;
        }
        if (!canBlock && settings.Mode == "block")
        {
            settings = settings with { Mode = "warn" }; // the agent has no way to receive a block
        }
        var blackbox = Path.Combine(root, HookRecorder.DirName);
        var t = GateState.Load(blackbox, session, config);
        var f = t.Freshness(config);
        var d = Decide(f, t.AnySourceChange, t.BlocksSincePass, settings, Reason(f, t, config));
        if (d.Action == GateAction.None)
        {
            return d;
        }
        var data = new JsonObject { ["state"] = f.Label, ["reason"] = d.Reason, ["max_blocks"] = d.MaxBlocks };
        if (d.Action == GateAction.Block)
        {
            data["block_no"] = d.BlockNo;
        }
        if (d.Action == GateAction.GaveUp)
        {
            data["blocks"] = d.BlockNo;
        }
        var record = new JsonObject
        {
            ["v"] = RecordBuilder.SchemaVersion,
            ["ts"] = now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
            ["session"] = session,
            ["event"] = "StopGate",
            ["kind"] = d.Action switch { GateAction.Block => "GuardBlocked", GateAction.Warn => "GuardWarned", _ => "GuardGaveUp" },
            ["actor"] = "system",
            ["data"] = data,
            ["raw_extra"] = new JsonObject(),
        };
        HookRecorder.Append(blackbox, record, now, config);
        return d;
    }

    /// <summary>What the agent reads: short and about the next action. "or explain why" is deliberate: the agent always has a way out.</summary>
    public static string Reason(Freshness f, FreshnessTracker t, BlackboxConfig config)
    {
        var clock = SessionAnalysis.Clock;
        var command = t.LastTest?.S("command") is { Length: > 0 } c ? c : "dotnet test";
        var text = f.State switch
        {
            VerificationState.Stale =>
                $"bbx: verification is STALE. {f.ChangeAfterTest.S("file")} changed at {clock(f.ChangeAfterTest!)}, after the last passing test run at {clock(f.LastTest!)}. " +
                $"Run the tests (e.g. \"{SessionAnalysis.OneLine(command, 60)}\") before finishing, or explain why tests can't run.",
            VerificationState.Failed =>
                $"bbx: the last test run failed{(f.LastTest.O("counts").I("f") is { } n ? $" ({n} failed)" : "")}. Fix the failures or explain them before finishing.",
            _ => "bbx: source files changed but no passing test run was recorded. Run the tests before finishing, or explain why tests can't run.",
        };
        if (t.IgnoredRun is not null)
        {
            text += $" Note: the last test run executed {t.IgnoredRun.O("counts").I("t") ?? 0} tests.";
        }
        if (!t.TestCommandSeen && config.TestCommands.Count == 0)
        {
            text += " If this project uses a custom test command, add it to .blackbox/config.json under commands.test.";
        }
        return text;
    }
}
