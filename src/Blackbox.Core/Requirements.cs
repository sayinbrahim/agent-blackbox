using System.Text.RegularExpressions;

namespace Blackbox.Core;

/// <summary>Finds requirement IDs (ORD-12, HLR-012, SRS-4.2.1) in prompts, branch names and commit messages.</summary>
public sealed class RequirementExtractor
{
    public const string DefaultPattern = @"[A-Z][A-Z0-9]*-\d+(\.\d+)*";

    private readonly Regex? _regex;

    private RequirementExtractor(Regex? regex) => _regex = regex;

    public string? Pattern => _regex?.ToString();

    /// <summary>Throws InvalidDataException on a bad pattern: right for readers, which report it.</summary>
    public static RequirementExtractor From(BlackboxConfig config) => From(config.RequirementPattern);

    public static RequirementExtractor From(string pattern)
    {
        try
        {
            return new(new Regex(pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200)));
        }
        catch (ArgumentException ex)
        {
            throw new InvalidDataException($"config.json: requirements.pattern is not a valid regex: {ex.Message}");
        }
    }

    /// <summary>A bad pattern finds nothing instead of throwing: the recorder must keep recording.</summary>
    public static RequirementExtractor Lenient(BlackboxConfig config)
    {
        try
        {
            return From(config);
        }
        catch (InvalidDataException)
        {
            return new(null);
        }
    }

    /// <summary>Distinct IDs, sorted ordinally. A regex timeout gives none rather than a guess.</summary>
    public IReadOnlyList<string> Find(string? text)
    {
        if (_regex is null || string.IsNullOrEmpty(text))
        {
            return [];
        }
        try
        {
            return [.. _regex.Matches(text).Select(m => m.Value).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        }
        catch (RegexMatchTimeoutException)
        {
            return [];
        }
    }
}
