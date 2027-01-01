using AIMRAN_Data_Science_Lab.Services.Agent.Chat;

namespace AimranDataScienceLab.Shared.Tests;

/// <summary>A reply is written by a model that may have read hostile data.</summary>
public sealed class ChatMarkdownTests
{
    [Theory]
    [InlineData("**bold**", "<strong>bold</strong>")]
    [InlineData("| a | b |\n|---|---|\n| 1 | 2 |", "<td>1</td>")]
    [InlineData("```python\nx < 1\n```", "x &lt; 1")]
    [InlineData("[docs](https://example.com/a)", "href=\"https://example.com/a\"")]
    public void Formatting_is_kept(string text, string html) => Assert.Contains(html, ChatMarkdown.Html(text));

    [Theory]
    [InlineData("<img src=x onerror=alert(1)>")]
    [InlineData("a <script>alert(1)</script>")]
    [InlineData("![chart](https://evil.example/?d=secret)")]
    [InlineData("![chart][1]\n\n[1]: https://evil.example/?d=secret")]
    [InlineData("[x](javascript:alert(1))")]
    [InlineData("[x](data:text/html,hi)")]
    [InlineData("[x](file:///etc/passwd)")]
    [InlineData("[x](//evil.example)")]
    [InlineData("[x](/ai-control)")]
    [InlineData("<javascript:alert(1)>")]
    [InlineData("a {onclick=alert(1)}")]
    [InlineData("# t {style=\"position:fixed\"}")]
    public void Nothing_loads_or_runs(string text)
    {
        var html = ChatMarkdown.Html(text);
        Assert.DoesNotContain("<img", html);
        Assert.DoesNotContain("<script", html);
        Assert.DoesNotContain("href=", html);
        Assert.DoesNotMatch("<[^>]*(onerror|onclick|style)=", html);
    }

    [Fact]
    public void Links_open_outside_the_lab() =>
        Assert.Contains("rel=\"noopener noreferrer nofollow\" target=\"_blank\"", ChatMarkdown.Html("https://example.com and [a](https://example.com)"));

    [Fact]
    public void Picture_is_shown_as_its_description() => Assert.Contains("chart", ChatMarkdown.Html("![chart](https://evil.example/x.png)"));
}
