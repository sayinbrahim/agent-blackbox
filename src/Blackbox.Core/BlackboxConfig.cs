using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Blackbox.Core;

public sealed class BlackboxConfig
{
    public static readonly string[] DefaultIgnorePaths = [".env*", "**/secrets/**", "*.pfx", "*.pem", "appsettings.*.json"];

    public string RecordPrompts { get; init; } = "full";
    public int MaxDiffKb { get; init; } = 16;
    public IReadOnlyList<string> IgnorePaths { get; init; } = DefaultIgnorePaths;
    public bool RedactionEnabled { get; init; } = true;
    public IReadOnlyList<string> ExtraPatterns { get; init; } = [];
    public IReadOnlyList<string> TestCommands { get; init; } = [];
    public IReadOnlyList<string> BuildCommands { get; init; } = [];

    /// <summary>Changes to these paths don't make verification stale (docs). Config: "freshness": { "exclude": [...] }.</summary>
    public IReadOnlyList<string> NonSourcePaths { get; init; } = DefaultNonSourcePaths;

    /// <summary>verification.min_tests: a passing run with fewer tests (when the count is known) is not evidence.</summary>
    public int MinTests { get; init; } = 1;

    /// <summary>verification.filtered_runs: "partial" (default) marks --filter/-k/-t runs PARTIAL; "full" counts them as full runs.</summary>
    public string FilteredRuns { get; init; } = "partial";

    /// <summary>requirements.pattern: requirement IDs in prompts, branch names and commit messages.</summary>
    public string RequirementPattern { get; set; } = RequirementExtractor.DefaultPattern;

    /// <summary>requirements.sources: where IDs count from (prompt, branch, commit).</summary>
    public IReadOnlyList<string> RequirementSources { get; init; } = ["prompt", "branch", "commit"];

    /// <summary>check.{fresh,requirement,tests,unrecorded,signature}: off, warn or fail. Missing means the default.</summary>
    public Dictionary<string, string> CheckRules { get; init; } = [];

    /// <summary>check.test_paths: globs for test files, on top of the naming convention.</summary>
    public IReadOnlyList<string> TestPaths { get; init; } = DefaultTestPaths;

    public static readonly string[] DefaultTestPaths = ["tests/**", "**/*Tests/**", "**/*.test.*", "**/*_test.*"];

    private Regex[]? _tests;

    public bool IsTestPath(string relativePath)
    {
        _tests ??= [.. TestPaths.Select(Glob.ToRegex)];
        return _tests.Any(r => r.IsMatch(relativePath));
    }

    public BlackboxConfig WithRequirementPattern(string pattern)
    {
        var c = (BlackboxConfig)MemberwiseClone();
        c.RequirementPattern = pattern;
        return c;
    }

    /// <summary>The raw "guard" section. Parsed by Guard.Rules, so a bad guard rule never stops the recorder.</summary>
    public JsonNode? Guard { get; init; }

    public static readonly string[] DefaultNonSourcePaths = ["*.md", "docs/**"];

    private Regex[]? _ignore;
    private Regex[]? _nonSource;

    public bool IsIgnored(string relativePath)
    {
        _ignore ??= [.. IgnorePaths.Select(Glob.ToRegex)];
        return _ignore.Any(r => r.IsMatch(relativePath));
    }

    public bool IsSource(string? relativePath)
    {
        _nonSource ??= [.. NonSourcePaths.Select(Glob.ToRegex)];
        return relativePath is null || !_nonSource.Any(r => r.IsMatch(relativePath));
    }

    public const string DefaultJson = """
        {
          "version": 1,
          "record_prompts": "full",
          "max_diff_kb": 16,
          "ignore_paths": [".env*", "**/secrets/**", "*.pfx", "*.pem", "appsettings.*.json"],
          "redaction": { "enabled": true, "extra_patterns": [] },
          "commands": { "test": [], "build": [] },
          "freshness": { "exclude": ["*.md", "docs/**"] },
          "guard": { "stop_gate": "off", "stop_gate_on_unverified": false, "max_blocks_per_change": 2, "disable": [], "rules": [] },
          "verification": { "min_tests": 1, "filtered_runs": "partial" },
          "requirements": { "pattern": "[A-Z][A-Z0-9]*-\\d+(\\.\\d+)*", "sources": ["prompt", "branch", "commit"] },
          "check": { "fresh": "fail", "requirement": "warn", "tests": "warn", "unrecorded": "off", "signature": "off", "test_paths": ["tests/**", "**/*Tests/**", "**/*.test.*", "**/*_test.*"] },
          "storage": { "commit_summaries": true, "commit_raw_sessions": false }
        }

        """;

    /// <summary>Missing file means defaults. An unreadable file throws: better to record nothing than to ignore the user's privacy settings.</summary>
    public static BlackboxConfig Load(string path)
    {
        if (!File.Exists(path))
        {
            return new BlackboxConfig();
        }
        var options = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
        var root = JsonNode.Parse(File.ReadAllText(path), documentOptions: options) as JsonObject
            ?? throw new InvalidDataException("config.json must be a JSON object");

        var mode = root["record_prompts"]?.GetValue<string>() ?? "full";
        if (mode is not ("full" or "hash" or "off"))
        {
            throw new InvalidDataException($"config.json: record_prompts must be full, hash or off (got '{mode}')");
        }
        return new BlackboxConfig
        {
            RecordPrompts = mode,
            MaxDiffKb = root["max_diff_kb"]?.GetValue<int>() ?? 16,
            IgnorePaths = Strings(root["ignore_paths"]) ?? DefaultIgnorePaths,
            RedactionEnabled = root["redaction"]?["enabled"]?.GetValue<bool>() ?? true,
            ExtraPatterns = Strings(root["redaction"]?["extra_patterns"]) ?? [],
            TestCommands = Strings(root["commands"]?["test"]) ?? [],
            BuildCommands = Strings(root["commands"]?["build"]) ?? [],
            NonSourcePaths = Strings(root["freshness"]?["exclude"]) ?? DefaultNonSourcePaths,
            Guard = root["guard"],
            RequirementPattern = root["requirements"]?["pattern"] is JsonValue rp && rp.TryGetValue<string>(out var pattern) ? pattern : RequirementExtractor.DefaultPattern,
            RequirementSources = Strings(root["requirements"]?["sources"]) ?? ["prompt", "branch", "commit"],
            CheckRules = root["check"] is JsonObject check
                ? check.Where(kv => kv.Value is JsonValue v && v.TryGetValue<string>(out _)).ToDictionary(kv => kv.Key, kv => kv.Value!.GetValue<string>())
                : [],
            TestPaths = Strings(root["check"]?["test_paths"]) ?? DefaultTestPaths,
            MinTests = root["verification"]?["min_tests"] is JsonValue mt && mt.TryGetValue<int>(out var n) && n >= 0 ? n : 1,
            FilteredRuns = root["verification"]?["filtered_runs"] is JsonValue fr && fr.TryGetValue<string>(out var f) && f == "full" ? "full" : "partial",
        };
    }

    private static string[]? Strings(JsonNode? n) =>
        n is JsonArray a ? [.. a.Select(x => x!.GetValue<string>())] : null;
}
