using Markdig;
using Markdig.Renderers.Html;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace AIMRAN_Data_Science_Lab.Services.Agent.Chat;

/// <summary>
/// Turns a reply into HTML that can't run or load anything. The model may have read data that tries to steer it, and even a
/// picture's address could carry that person's data to a website.
/// </summary>
public static class ChatMarkdown
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().DisableHtml().UsePipeTables().UseEmphasisExtras().UseTaskLists().UseAutoLinks().Build();

    public static string Html(string text)
    {
        var document = Markdown.Parse(text, Pipeline);
        foreach (var link in document.Descendants<LinkInline>().ToList())
        {
            if (!link.IsImage && IsWeb(link.GetDynamicUrl?.Invoke() ?? link.Url)) Outside(link);
            else
            {
                // Keep the words, drop the link.
                Inline after = link;
                while (link.FirstChild is { } child)
                {
                    child.Remove();
                    after.InsertAfter(child);
                    after = child;
                }
                link.Remove();
            }
        }
        foreach (var link in document.Descendants<AutolinkInline>().ToList())
        {
            if (!link.IsEmail && IsWeb(link.Url)) Outside(link);
            else link.ReplaceBy(new LiteralInline(link.Url));
        }
        return document.ToHtml(Pipeline);
    }

    private static bool IsWeb(string? address) => Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
        && (address!.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || address.StartsWith("https://", StringComparison.OrdinalIgnoreCase));

    private static void Outside(IMarkdownObject link)
    {
        var attributes = link.GetAttributes();
        attributes.AddProperty("rel", "noopener noreferrer nofollow");
        attributes.AddProperty("target", "_blank");
    }
}
