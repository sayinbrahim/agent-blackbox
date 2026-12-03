using Blackbox.Core;

namespace Blackbox.Core.Tests;

public class MarkdownEscapeTests
{
    [Theory]
    [InlineData("src/Orders/OrderService.cs", "src/Orders/OrderService.cs")]
    [InlineData("![x](https://evil.example/p.png)", "\\!\\[x\\]\\(https://evil.example/p.png\\)")]
    [InlineData("<img src=x onerror=alert(1)>", "&lt;img src=x onerror=alert\\(1\\)&gt;")]
    [InlineData("a|b", "a\\|b")]
    [InlineData("**bold** _it_ `code`", "\\*\\*bold\\*\\* \\_it\\_ \\`code\\`")]
    [InlineData("line one\nline two\r\n", "line one line two")]
    [InlineData("ping @everyone and @octocat", "ping @​everyone and @​octocat")]
    [InlineData("<!-- bbx-flight-report -->", "&lt;\\!-- bbx-flight-report --&gt;")]
    public void Text_NeutralizesMarkdownHtmlAndMentions(string input, string expected) =>
        Assert.Equal(expected, MarkdownEscape.Text(input));

    [Fact]
    public void Text_IsCutTo120Characters()
    {
        var s = MarkdownEscape.Text(new string('a', 300));
        Assert.Equal(120, s.Length);
        Assert.EndsWith("…", s);
    }

    [Theory]
    [InlineData("dotnet test --filter Orders", "`dotnet test --filter Orders`")]
    [InlineData("rm `whoami`", "`rm 'whoami'`")]
    [InlineData("@team <b>x</b>\nnext", "`@​team <b>x</b> next`")]
    [InlineData("", "``")]
    public void Code_IsASafeCodeSpan(string input, string expected) => Assert.Equal(expected, MarkdownEscape.Code(input));
}
