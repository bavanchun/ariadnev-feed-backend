using System.Globalization;
using AriadnevFeed.Api.Hypermedia;
using AriadnevFeed.Application.Feed;

namespace AriadnevFeed.Api.Feed;

public static class FeedItemMapping
{
    public const string OriginalMediaType = "text/html";

    public static FeedSource ToSource(FeedSourceView source)
    {
        ArgumentNullException.ThrowIfNull(source);
        ValidateHttpUri(source.SiteUrl, nameof(source));

        var siteUrl = source.SiteUrl.AbsoluteUri;
        return new FeedSource(
            source.Id,
            source.Name,
            siteUrl,
            new FeedSourceLinks(new Link(siteUrl)));
    }

    public static FeedItem ToItem(FeedItemView item, string itemPath, string collectionPath)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentException.ThrowIfNullOrWhiteSpace(itemPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(collectionPath);
        ValidateHttpUri(item.OriginalUrl, nameof(item));

        return new FeedItem(
            item.Id,
            item.Title,
            item.Excerpt,
            item.Language,
            item.PublishedAt,
            item.ListedAt,
            new FeedItemLinks(
                Self: new Link(itemPath),
                Original: new Link(item.OriginalUrl.AbsoluteUri, Title: item.Title, Type: OriginalMediaType),
                Collection: new Link(collectionPath)),
            new FeedItemEmbedded(ToSource(item.Source)));
    }

    public static FeedItemCollectionResource ToCollection(
        FeedItemPage page,
        int limit,
        string collectionPath,
        string? normalizedCursor,
        Func<Guid, string> itemPathFactory)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, ListFeedItems.MinLimit);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, ListFeedItems.MaxLimit);
        ArgumentException.ThrowIfNullOrWhiteSpace(collectionPath);
        ArgumentNullException.ThrowIfNull(itemPathFactory);

        var selfHref = BuildCollectionHref(collectionPath, normalizedCursor, limit);
        var nextLink = page.Next is { } next
            ? new Link(BuildCollectionHref(collectionPath, CursorCodec.Encode(next.ListedAt, next.Id), limit))
            : null;
        var items = page.Items
            .Select(item => ToItem(item, itemPathFactory(item.Id), collectionPath))
            .ToArray();

        return new FeedItemCollectionResource(
            limit,
            new FeedItemCollectionLinks(new Link(selfHref), nextLink),
            new FeedItemCollectionEmbedded(items));
    }

    public static string BuildCollectionHref(string collectionPath, string? cursor, int limit)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(collectionPath);

        return string.IsNullOrEmpty(cursor)
            ? string.Create(CultureInfo.InvariantCulture, $"{collectionPath}?limit={limit}")
            : string.Create(CultureInfo.InvariantCulture, $"{collectionPath}?cursor={Uri.EscapeDataString(cursor)}&limit={limit}");
    }

    public static bool IsAbsoluteHttpUri(Uri? uri) =>
        uri is { IsAbsoluteUri: true } &&
        (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
         string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));

    private static void ValidateHttpUri(Uri uri, string parameterName)
    {
        if (!IsAbsoluteHttpUri(uri))
        {
            throw new ArgumentException("URI must be an absolute http or https URL.", parameterName);
        }
    }
}
