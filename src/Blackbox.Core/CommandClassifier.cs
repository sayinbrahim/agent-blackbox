using System.Text.RegularExpressions;

namespace Blackbox.Core;

public enum CommandKind { Other, Test, Build, Delete }

/// <summary>
/// Recognizes test, build and delete commands. A command counts only where a simple command starts with it: text inside quotes
/// or a heredoc, or an argument to echo/grep, is not a test run, so test evidence can't be faked by mentioning a test command.
/// </summary>
public sealed partial class CommandClassifier(BlackboxConfig config)
{
    private readonly Regex[] _extraTest = [.. config.TestCommands.Select(Custom)];
    private readonly Regex[] _extraBuild = [.. config.BuildCommands.Select(Custom)];

    public CommandKind Classify(string command)
    {
        if (TestCommand(command) is not null)
        {
            return CommandKind.Test;
        }
        var segments = Segments(command).ToList();
        if (segments.Any(s => Build().IsMatch(s)) || _extraBuild.Any(r => r.IsMatch(command)))
        {
            return CommandKind.Build;
        }
        return segments.Any(s => Delete().IsMatch(s)) ? CommandKind.Delete : CommandKind.Other;
    }

    /// <summary>The simple command that runs the tests (e.g. "dotnet test --no-build"), or null. Config patterns match the whole command.</summary>
    public string? TestCommand(string command) =>
        Segments(command).FirstOrDefault(s => Test().IsMatch(s))
        ?? (_extraTest.Any(r => r.IsMatch(command)) ? SessionAnalysis.OneLine(command, 120) : null);

    /// <summary>Simple commands, with heredoc bodies dropped, quoted text blanked and leading VAR=x / env / time / sudo removed.</summary>
    private static IEnumerable<string> Segments(string command)
    {
        var text = Quoted().Replace(Heredoc().Replace(command, ""), "''");
        foreach (var raw in Separators().Split(text))
        {
            var s = Prefix().Replace(raw.Trim(), "");
            if (s.Length > 0)
            {
                yield return s;
            }
        }
    }

    private static Regex Custom(string pattern) => new(pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));

    // <<'EOF' ... EOF (also <<EOF, <<-EOF, <<"EOF"): the body is data for the command, not commands.
    [GeneratedRegex(@"<<-?\s*['""]?(\w+)['""]?[^\n]*\n.*?\n\s*\1\b", RegexOptions.Singleline)]
    private static partial Regex Heredoc();

    [GeneratedRegex(@"'[^']*'|""(?:[^""\\]|\\.)*""")]
    private static partial Regex Quoted();

    [GeneratedRegex(@"&&|\|\||[;|\n]")]
    private static partial Regex Separators();

    [GeneratedRegex(@"^(?:(?:\w+=\S*|env|time|sudo|&)\s+)*")]
    private static partial Regex Prefix();

    [GeneratedRegex(@"^(?:(?:python3?|py)\s+-m\s+|uv\s+run\s+|poetry\s+run\s+|npx\s+)?(?:dotnet\s+test|npm\s+(?:run\s+)?test|pnpm\s+(?:run\s+)?test|yarn\s+test|pytest|go\s+test|cargo\s+test|mvn\s+test|(?:\./)?gradlew?\s+test)\b[^|]*")]
    private static partial Regex Test();

    [GeneratedRegex(@"^(?:npx\s+)?(?:dotnet\s+build|npm\s+run\s+build|go\s+build|cargo\s+build|mvn\s+package|tsc)\b")]
    private static partial Regex Build();

    [GeneratedRegex(@"^(?:rm|del|rmdir|Remove-Item|git\s+rm)\s", RegexOptions.IgnoreCase)]
    private static partial Regex Delete();
}
