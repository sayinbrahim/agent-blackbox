using System.Text;

namespace Blackbox.Core;

/// <summary>
/// Puts repository content (paths, commands, branch names, requirement IDs) into Markdown that GitHub renders, such as a PR comment.
/// That content is not ours: it must not render as links, images or HTML, break a table, or @mention anyone.
/// </summary>
public static class MarkdownEscape
{
    public const int MaxLength = 120;

    /// <summary>Plain text: one line, at most 120 characters, Markdown and HTML neutralized, @mentions broken with a zero-width space.</summary>
    public static string Text(string? s)
    {
        var line = Cut(OneLine(s));
        var sb = new StringBuilder(line.Length + 16);
        foreach (var c in line)
        {
            switch (c)
            {
                case '<':
                    sb.Append("&lt;");
                    break;
                case '>':
                    sb.Append("&gt;");
                    break;
                case '&':
                    sb.Append("&amp;");
                    break;
                case '@':
                    sb.Append("@​");
                    break;
                case '\\' or '`' or '*' or '_' or '[' or ']' or '(' or ')' or '!' or '|' or '#' or '~':
                    sb.Append('\\').Append(c);
                    break;
                default:
                    sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }

    /// <summary>A code span: nothing inside renders except a backtick, so backticks become quotes; one line, cut, mentions broken.</summary>
    public static string Code(string? s) =>
        "`" + Cut(OneLine(s).Replace('`', '\'').Replace("|", "\\|")).Replace("@", "@​") + "`";

    private static string OneLine(string? s) =>
        string.Join(' ', (s ?? "").Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)).Trim();

    private static string Cut(string s) => s.Length <= MaxLength ? s : s[..(MaxLength - 1)] + "…";
}
