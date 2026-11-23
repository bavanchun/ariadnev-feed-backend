using System.Text;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using AriadnevFeed.Domain.Ingestion;

namespace AriadnevFeed.Infrastructure.Ingestion;

internal static class HtmlTextExtractor
{
    private static readonly HashSet<string> SkippedTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "SCRIPT",
        "STYLE",
        "NOSCRIPT",
        "TEMPLATE",
        "HEAD",
        "SVG",
    };

    private static readonly HashSet<string> BlockTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "ADDRESS",
        "ARTICLE",
        "ASIDE",
        "BLOCKQUOTE",
        "BR",
        "DD",
        "DIV",
        "DL",
        "DT",
        "FIGCAPTION",
        "FIGURE",
        "FOOTER",
        "H1",
        "H2",
        "H3",
        "H4",
        "H5",
        "H6",
        "HEADER",
        "HR",
        "LI",
        "MAIN",
        "NAV",
        "OL",
        "P",
        "PRE",
        "SECTION",
        "TABLE",
        "TD",
        "TH",
        "TR",
        "UL",
    };

    public static string ToPlainText(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return string.Empty;
        }

        var parser = new HtmlParser();
        using var document = parser.ParseDocument(html);
        var root = (INode?)document.Body ?? document.DocumentElement;
        if (root is null)
        {
            return string.Empty;
        }

        var builder = new StringBuilder(html.Length);
        AppendText(root, builder);
        return SourceEntry.NormalizeWhitespace(builder.ToString());
    }

    private static void AppendText(INode node, StringBuilder builder)
    {
        if (node is IText textNode)
        {
            builder.Append(textNode.Data);
            return;
        }

        var isBlock = false;
        if (node is IElement element)
        {
            if (SkippedTags.Contains(element.TagName))
            {
                return;
            }

            isBlock = BlockTags.Contains(element.TagName);
            if (isBlock)
            {
                builder.Append(' ');
            }
        }

        foreach (var child in node.ChildNodes)
        {
            AppendText(child, builder);
        }

        if (isBlock)
        {
            builder.Append(' ');
        }
    }
}
