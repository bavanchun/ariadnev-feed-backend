using System.ServiceModel.Syndication;
using System.Xml;
using AriadnevFeed.Application.Ingestion;
using AriadnevFeed.Domain.Ingestion;

namespace AriadnevFeed.Infrastructure.Ingestion;

internal sealed class SyndicationFeedParser : IFeedParser
{
    private const long MaxDocumentCharacters = 4L * 1024 * 1024;
    private const long MaxEntityCharacters = 1024;
    private const string ContentNamespace = "http://purl.org/rss/1.0/modules/content/";
    private const string DublinCoreNamespace = "http://purl.org/dc/elements/1.1/";
    private const string XmlNamespace = "http://www.w3.org/XML/1998/namespace";

    private static readonly XmlQualifiedName XmlLangAttribute = new("lang", XmlNamespace);

    public ParsedFeed Parse(Stream content, FeedSource source, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(source);

        var feed = LoadFeed(content);
        var entries = new List<SourceEntry>();
        var skipped = 0;

        foreach (var item in feed.Items)
        {
            if (SourceEntry.TryCreate(
                item.Id,
                ExtractTitle(item),
                ExtractOriginalUrl(item),
                ExtractPlainTextExcerpt(item),
                ExtractItemLanguage(item),
                source.Language,
                ExtractPublishedAt(item),
                now,
                source.ExcerptPermitted,
                source.ExcerptMaxLength,
                out var entry) && entry is not null)
            {
                entries.Add(entry);
            }
            else
            {
                skipped++;
            }
        }

        return new ParsedFeed(entries, skipped);
    }

    private static SyndicationFeed LoadFeed(Stream content)
    {
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxDocumentCharacters,
                MaxCharactersFromEntities = MaxEntityCharacters,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true,
                CloseInput = false,
            };

            using var reader = XmlReader.Create(content, settings);
            return SyndicationFeed.Load(reader);
        }
        catch (Exception exception) when (exception is XmlException or InvalidOperationException or NotSupportedException or FormatException)
        {
            throw new FeedParseException("Feed XML could not be parsed.", exception);
        }
    }

    private static string? ExtractTitle(SyndicationItem item)
    {
        if (item.Title is null || string.IsNullOrWhiteSpace(item.Title.Text))
        {
            return null;
        }

        if (string.Equals(item.Title.Type, "html", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(item.Title.Type, "xhtml", StringComparison.OrdinalIgnoreCase))
        {
            return HtmlTextExtractor.ToPlainText(item.Title.Text);
        }

        return item.Title.Text;
    }

    private static string? ExtractOriginalUrl(SyndicationItem item)
    {
        SyndicationLink? fallback = null;
        foreach (var link in item.Links)
        {
            if (link.Uri is null || !link.Uri.IsAbsoluteUri)
            {
                continue;
            }

            if (string.IsNullOrEmpty(link.RelationshipType) ||
                string.Equals(link.RelationshipType, "alternate", StringComparison.OrdinalIgnoreCase))
            {
                return link.Uri.AbsoluteUri;
            }

            fallback ??= link;
        }

        return fallback?.Uri?.AbsoluteUri;
    }

    private static string? ExtractPlainTextExcerpt(SyndicationItem item)
    {
        var raw = item.Summary?.Text;

        if (string.IsNullOrWhiteSpace(raw) && item.Content is TextSyndicationContent textContent)
        {
            raw = textContent.Text;
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            raw = ReadExtensionString(item, "encoded", ContentNamespace);
        }

        return string.IsNullOrWhiteSpace(raw) ? null : HtmlTextExtractor.ToPlainText(raw);
    }

    private static string? ExtractItemLanguage(SyndicationItem item)
    {
        if (item.AttributeExtensions.TryGetValue(XmlLangAttribute, out var xmlLang) &&
            !string.IsNullOrWhiteSpace(xmlLang))
        {
            return xmlLang;
        }

        return ReadExtensionString(item, "language", DublinCoreNamespace)
            ?? ReadExtensionString(item, "language", string.Empty);
    }

    private static DateTimeOffset? ExtractPublishedAt(SyndicationItem item)
    {
        if (item.PublishDate != DateTimeOffset.MinValue)
        {
            return item.PublishDate;
        }

        if (item.LastUpdatedTime != DateTimeOffset.MinValue)
        {
            return item.LastUpdatedTime;
        }

        return null;
    }

    private static string? ReadExtensionString(SyndicationItem item, string localName, string namespaceUri)
    {
        foreach (var extension in item.ElementExtensions)
        {
            if (string.Equals(extension.OuterName, localName, StringComparison.Ordinal) &&
                string.Equals(extension.OuterNamespace, namespaceUri, StringComparison.Ordinal))
            {
                try
                {
                    var value = extension.GetObject<string>();
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        return value;
                    }
                }
                catch (XmlException)
                {
                    // Skip unreadable extension nodes without failing the batch.
                }
            }
        }

        return null;
    }
}
