using System.Text.Json;
using AriadnevFeed.Api.Feed;
using AriadnevFeed.Api.Hypermedia;
using AriadnevFeed.Application.Feed;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace AriadnevFeed.Api.ContractTests;

public sealed class FeedItemMappingTests
{
    [Fact]
    public void MapsFeedItemWithAbsoluteHttpOriginalLinkAndEmbeddedSourceWithoutSelfLink()
    {
        var sourceId = Guid.CreateVersion7();
        var itemId = Guid.CreateVersion7();
        var publishedAt = new DateTimeOffset(2026, 11, 20, 10, 0, 0, TimeSpan.Zero);
        var listedAt = new DateTimeOffset(2026, 11, 20, 10, 5, 0, TimeSpan.Zero);
        var view = new FeedItemView(
            itemId,
            "Building fast web apps",
            new Uri("https://web.dev/blog/fast-web-apps"),
            "Plain-text summary of the article.",
            "en",
            publishedAt,
            listedAt,
            new FeedSourceView(sourceId, "web-dev-blog", "web.dev Blog", new Uri("https://web.dev/blog/")));

        var resource = FeedItemMapping.ToItem(view, $"/v1/feed/items/{itemId:D}", "/v1/feed/items");

        Assert.Equal(itemId, resource.Id);
        Assert.Equal("Building fast web apps", resource.Title);
        Assert.Equal("Plain-text summary of the article.", resource.Excerpt);
        Assert.Equal("en", resource.Language);
        Assert.Equal(publishedAt, resource.PublishedAt);
        Assert.Equal(listedAt, resource.ListedAt);

        Assert.Equal($"/v1/feed/items/{itemId:D}", resource.Links.Self.Href);
        Assert.Equal("/v1/feed/items", resource.Links.Collection.Href);
        Assert.Equal("https://web.dev/blog/fast-web-apps", resource.Links.Original.Href);
        Assert.Equal("text/html", resource.Links.Original.Type);
        Assert.Equal("Building fast web apps", resource.Links.Original.Title);
        Assert.True(Uri.TryCreate(resource.Links.Original.Href, UriKind.Absolute, out var parsedOriginal));
        Assert.True(
            string.Equals(parsedOriginal.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(parsedOriginal.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));

        var source = resource.Embedded.Source;
        Assert.Equal(sourceId, source.Id);
        Assert.Equal("web.dev Blog", source.Name);
        Assert.Equal("https://web.dev/blog/", source.SiteUrl);
        Assert.Equal("https://web.dev/blog/", source.Links.Site.Href);
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///etc/passwd")]
    [InlineData("ftp://example.com/article")]
    public void RejectsNonHttpOriginalOrSourceUrls(string disallowedUri)
    {
        var sourceId = Guid.CreateVersion7();
        var now = DateTimeOffset.UtcNow;
        var badItem = new FeedItemView(
            Guid.CreateVersion7(),
            "Title",
            new Uri(disallowedUri, UriKind.Absolute),
            null,
            "en",
            null,
            now,
            new FeedSourceView(sourceId, "valid-source", "Valid Source", new Uri("https://example.com/")));

        Assert.Throws<ArgumentException>(() => FeedItemMapping.ToItem(badItem, "/v1/feed/items/1", "/v1/feed/items"));

        var badSource = new FeedSourceView(sourceId, "bad-source", "Bad Source", new Uri(disallowedUri, UriKind.Absolute));
        Assert.Throws<ArgumentException>(() => FeedItemMapping.ToSource(badSource));
    }

    [Fact]
    public async Task MapsCollectionWithNormalizedSelfLinkOptionalNextLinkAndNoTemplates()
    {
        var listedAt = new DateTimeOffset(2026, 11, 22, 12, 0, 0, TimeSpan.Zero);
        var itemId = Guid.CreateVersion7();
        var itemView = new FeedItemView(
            itemId,
            "First entry",
            new Uri("http://example.org/posts/first"),
            Excerpt: null,
            "vi",
            PublishedAt: null,
            listedAt,
            new FeedSourceView(Guid.CreateVersion7(), "example-org", "Example Org", new Uri("https://example.org/")));

        var nextPosition = new FeedItemPosition(listedAt, itemId);
        var withNext = FeedItemMapping.ToCollection(
            new FeedItemPage([itemView], nextPosition),
            limit: 10,
            collectionPath: "/v1/feed/items",
            normalizedCursor: null,
            id => $"/v1/feed/items/{id:D}");

        Assert.Equal(10, withNext.PageSize);
        Assert.Equal("/v1/feed/items?limit=10", withNext.Links.Self.Href);
        Assert.NotNull(withNext.Links.Next);
        var expectedNextCursor = CursorCodec.Encode(listedAt, itemId);
        Assert.Equal($"/v1/feed/items?cursor={expectedNextCursor}&limit=10", withNext.Links.Next.Href);
        Assert.Single(withNext.Embedded.Items);

        var lastPage = FeedItemMapping.ToCollection(
            new FeedItemPage([itemView], Next: null),
            limit: 10,
            collectionPath: "/v1/feed/items",
            normalizedCursor: expectedNextCursor,
            id => $"/v1/feed/items/{id:D}");

        Assert.Equal($"/v1/feed/items?cursor={expectedNextCursor}&limit=10", lastPage.Links.Self.Href);
        Assert.Null(lastPage.Links.Next);

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Method = HttpMethods.Get;
        httpContext.Request.Headers.Accept = HalNegotiation.HalForms;
        httpContext.Response.Body = new MemoryStream();
        await HalResults.Ok(httpContext, lastPage, CachePolicy.Public(TimeSpan.FromSeconds(60))).ExecuteAsync(httpContext);

        httpContext.Response.Body.Position = 0;
        using var json = JsonDocument.Parse(httpContext.Response.Body);
        var root = json.RootElement;
        Assert.Equal(10, root.GetProperty("pageSize").GetInt32());
        Assert.False(root.TryGetProperty("_templates", out _));
        Assert.False(root.GetProperty("_links").TryGetProperty("next", out _));
        var embeddedSource = root.GetProperty("_embedded").GetProperty("items")[0].GetProperty("_embedded").GetProperty("source");
        Assert.False(embeddedSource.GetProperty("_links").TryGetProperty("self", out _));
        Assert.Equal("https://example.org/", embeddedSource.GetProperty("_links").GetProperty("site").GetProperty("href").GetString());
    }
}
