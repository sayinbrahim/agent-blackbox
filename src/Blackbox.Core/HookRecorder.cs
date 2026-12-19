using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Blackbox.Core;

public static class HookRecorder
{
    public const string DirName = ".blackbox";

    /// <summary>Finds the nearest directory (walking up) that contains .blackbox/.</summary>
    public static string? FindRoot(string? start)
    {
        for (var dir = string.IsNullOrEmpty(start) ? null : new DirectoryInfo(start); dir is not null; dir = dir.Parent)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, DirName)))
            {
                return dir.FullName;
            }
        }
        return null;
    }

    /// <summary>Records one hook payload. Returns the project root it wrote to, or null when the project has no .blackbox/. Throws on errors; the caller must swallow them.</summary>
    public static string? Record(string eventArg, string stdinJson, string? projectDir, string bbxVersion, DateTimeOffset now, string agent = AgentAdapter.ClaudeCode, List<JsonObject>? appended = null)
    {
        var raw = JsonNode.Parse(stdinJson) as JsonObject ?? throw new InvalidDataException("hook input is not a JSON object");
        var inputs = AgentAdapter.Normalize(agent, raw, eventArg);
        var root = FindRoot(projectDir) ?? inputs.Select(i => FindRoot(i["cwd"] is JsonValue v && v.TryGetValue<string>(out var c) ? c : null)).FirstOrDefault(r => r is not null);
        if (root is null)
        {
            return null;
        }
        try
        {
            var blackbox = Path.Combine(root, DirName);
            var config = BlackboxConfig.Load(Path.Combine(blackbox, "config.json"));
            var builder = new RecordBuilder(root, config, bbxVersion);
            foreach (var input in inputs)
            {
                var record = Append(blackbox, builder.Build(input, eventArg, now), now, config);
                appended?.Add(record);
                if (record.Kind() == "SessionEnded")
                {
                    WriteSummary(root, record, config, now);
                }
            }
            return root;
        }
        catch (Exception ex)
        {
            throw new RecorderException(root, ex);
        }
    }

    /// <summary>Appends a record and steps the Stop gate's state cache. A cache failure is logged; the record stands.</summary>
    public static JsonObject Append(string blackboxDir, JsonObject record, DateTimeOffset now, BlackboxConfig config) =>
        // With the gate off nothing reads the cache, so the hot path does no extra I/O; a later Stop with the gate on rebuilds it.
        new SessionStore(blackboxDir).Append(record, now, onAppended: GateSettings.From(config).Mode == "off" ? null : (path, r) =>
        {
            try
            {
                GateState.Update(blackboxDir, path, r, config);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException)
            {
                LogError(Path.GetDirectoryName(blackboxDir)!, ex, now);
            }
        });

    /// <summary>The evidence summary for CI. A failure is logged; the session log is what matters.</summary>
    private static void WriteSummary(string root, JsonObject ended, BlackboxConfig config, DateTimeOffset now)
    {
        try
        {
            if (new SessionStore(Path.Combine(root, DirName)).FindSessionFile(ended.S("session") ?? "") is { } file)
            {
                ECDsa? key = null;
                try
                {
                    key = SummarySigning.LoadPrivateKey(SummarySigning.PrivateKeyPath());
                }
                catch (InvalidDataException ex)
                {
                    LogError(root, ex, now); // a broken key must not cost the summary: write it unsigned
                }
                using (key)
                {
                    Summaries.Write(root, SessionLog.Load(file), config, key);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException or InvalidDataException or CryptographicException)
        {
            LogError(root, ex, now);
        }
    }

    public static void LogError(string root, Exception ex, DateTimeOffset now)
    {
        // shortcut: errors.log grows without rotation; add a size cap if it ever becomes noisy.
        var line = $"{now.UtcDateTime:O} {ex.GetType().Name}: {ex.Message}{Environment.NewLine}{ex.StackTrace}{Environment.NewLine}";
        File.AppendAllText(Path.Combine(root, DirName, "errors.log"), line, Encoding.UTF8);
    }
}

public sealed class RecorderException(string root, Exception inner) : Exception(inner.Message, inner)
{
    public string Root { get; } = root;
}
