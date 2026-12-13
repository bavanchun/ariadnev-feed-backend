using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using AriadnevFeed.Api.Hypermedia;
using AriadnevFeed.Application.Feed;
using AriadnevFeed.Application.Ingestion.Events;
using AriadnevFeed.Application.Platform;
using AriadnevFeed.Infrastructure.Persistence;
using AriadnevFeed.Tests.Support;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace AriadnevFeed.Api.IntegrationTests.Feed;

public sealed class FeedApiTests(PlatformContainers platform) : IClassFixture<PlatformContainers>
{
    [Fact]
    public async Task ListsWithDefaultLimitFollowsNextCursorThroughAllItemsAndSurvivesHeadGrowth()
    {
        var token = TestContext.Current.CancellationToken;
        await ResetFeedTablesAsync(token);
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();

        var sourceId = Guid.CreateVersion7();
        var baseTime = new DateTimeOffset(2026, 11, 20, 8, 0, 0, TimeSpan.Zero);
        await SeedFeedItemsAsync(factory.Services, sourceId, count: 25, baseTime, prefix: "initial", token);

        using var firstResponse = await SendHalGetAsync(client, "/v1/feed/items", HalNegotiation.HalForms, token);
        AssertPublicHalOk(firstResponse, HalNegotiation.HalForms);

        using var firstPage = JsonDocument.Parse(await firstResponse.Content.ReadAsStringAsync(token));
        var firstRoot = firstPage.RootElement;
        Assert.Equal(20, firstRoot.GetProperty("pageSize").GetInt32());
        Assert.Equal("/v1/feed/items?limit=20", firstRoot.GetProperty("_links").GetProperty("self").GetProperty("href").GetString());
        Assert.False(firstRoot.TryGetProperty("_templates", out _));

        var firstItems = firstRoot.GetProperty("_embedded").GetProperty("items");
        Assert.Equal(20, firstItems.GetArrayLength());
        var collected = firstItems.EnumerateArray().Select(ExtractOrderKey).ToList();
        var nextHref = firstRoot.GetProperty("_links").GetProperty("next").GetProperty("href").GetString();
        Assert.False(string.IsNullOrWhiteSpace(nextHref));

        await SeedFeedItemsAsync(factory.Services, sourceId, count: 3, baseTime.AddHours(6), prefix: "head-growth", token);

        using var secondResponse = await SendHalGetAsync(client, nextHref, HalNegotiation.HalForms, token);
        Assert.Equal(HttpStatusCode.OK, secondResponse.StatusCode);
        using var secondPage = JsonDocument.Parse(await secondResponse.Content.ReadAsStringAsync(token));
        var secondRoot = secondPage.RootElement;
        Assert.Equal(20, secondRoot.GetProperty("pageSize").GetInt32());
        Assert.Equal(nextHref, secondRoot.GetProperty("_links").GetProperty("self").GetProperty("href").GetString());
        Assert.False(secondRoot.GetProperty("_links").TryGetProperty("next", out _));

        var secondItems = secondRoot.GetProperty("_embedded").GetProperty("items");
        Assert.Equal(5, secondItems.GetArrayLength());
        collected.AddRange(secondItems.EnumerateArray().Select(ExtractOrderKey));

        AssertStrictDescendingOrder(collected, expectedCount: 25);
    }

    [Theory]
    [InlineData("/v1/feed/items?limit=0", "limit")]
    [InlineData("/v1/feed/items?limit=51", "limit")]
    [InlineData("/v1/feed/items?limit=abc", "limit")]
    [InlineData("/v1/feed/items?limit=-5", "limit")]
    [InlineData("/v1/feed/items?cursor=tampered-not-a-valid-cursor", "cursor")]
    [InlineData("/v1/feed/items?cursor=", "cursor")]
    public async Task RejectsInvalidLimitAndTamperedCursorWithBadRequestProblem(string path, string expectedErrorField)
    {
        var token = TestContext.Current.CancellationToken;
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();

        using var response = await SendHalGetAsync(client, path, HalNegotiation.HalForms, token);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(Problems.MediaType, response.Content.Headers.ContentType?.MediaType);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        var root = doc.RootElement;
        Assert.Equal(Problems.DefaultType, root.GetProperty("type").GetString());
        Assert.Equal(StatusCodes.Status400BadRequest, root.GetProperty("status").GetInt32());
        if (string.Equals(expectedErrorField, "cursor", StringComparison.Ordinal))
        {
            Assert.Equal("Invalid cursor", root.GetProperty("title").GetString());
        }

        Assert.True(root.GetProperty("errors").TryGetProperty(expectedErrorField, out var fieldErrors));
        Assert.True(fieldErrors.GetArrayLength() > 0);
    }

    [Fact]
    public async Task RejectsCursorOverMaximumLengthWithBadRequestProblem()
    {
        var token = TestContext.Current.CancellationToken;
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();

        var oversizedCursor = new string('a', 201);
        using var response = await SendHalGetAsync(client, $"/v1/feed/items?cursor={oversizedCursor}", HalNegotiation.HalForms, token);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(Problems.MediaType, response.Content.Headers.ContentType?.MediaType);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        Assert.Equal("Invalid cursor", doc.RootElement.GetProperty("title").GetString());
        Assert.True(doc.RootElement.GetProperty("errors").TryGetProperty("cursor", out _));
    }

    [Fact]
    public async Task ReturnsFeedItemDetailWithEmbeddedSourceOriginalLinkAndNotFoundForUnknownId()
    {
        var token = TestContext.Current.CancellationToken;
        await ResetFeedTablesAsync(token);
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();

        var sourceId = Guid.CreateVersion7();
        var baseTime = new DateTimeOffset(2026, 11, 21, 9, 30, 0, TimeSpan.Zero);
        await SeedFeedItemsAsync(factory.Services, sourceId, count: 1, baseTime, prefix: "detail", token);

        var itemSelfHref = await GetFirstItemHrefAsync(client, "/v1/feed/items?limit=1", HalNegotiation.HalForms, token);

        using var detailResponse = await SendHalGetAsync(client, itemSelfHref, HalNegotiation.HalForms, token);
        AssertPublicHalOk(detailResponse, HalNegotiation.HalForms);

        using var detailDoc = JsonDocument.Parse(await detailResponse.Content.ReadAsStringAsync(token));
        AssertDetailPayload(detailDoc.RootElement, itemSelfHref, sourceId);

        var missingId = Guid.CreateVersion7();
        using var notFoundResponse = await SendHalGetAsync(client, $"/v1/feed/items/{missingId:D}", HalNegotiation.HalForms, token);
        Assert.Equal(HttpStatusCode.NotFound, notFoundResponse.StatusCode);
        Assert.Equal(Problems.MediaType, notFoundResponse.Content.Headers.ContentType?.MediaType);
        using var notFoundDoc = JsonDocument.Parse(await notFoundResponse.Content.ReadAsStringAsync(token));
        Assert.Equal(StatusCodes.Status404NotFound, notFoundDoc.RootElement.GetProperty("status").GetInt32());
    }

    [Fact]
    public async Task HonoursETagConditionalRequestsAndHalNegotiationWithVaryAccept()
    {
        var token = TestContext.Current.CancellationToken;
        await ResetFeedTablesAsync(token);
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();

        await SeedFeedItemsAsync(factory.Services, Guid.CreateVersion7(), count: 2, new DateTimeOffset(2026, 11, 22, 10, 0, 0, TimeSpan.Zero), "cache", token);

        await AssertConditionalETagAsync(client, "/v1/feed/items?limit=5", HalNegotiation.HalForms, token);

        var detailHref = await GetFirstItemHrefAsync(client, "/v1/feed/items?limit=5", HalNegotiation.Hal, token);
        await AssertConditionalETagAsync(client, detailHref, HalNegotiation.Hal, token);

        await AssertNotAcceptableAsync(client, "/v1/feed/items", token);
        await AssertNotAcceptableAsync(client, detailHref, token);
    }

    private static void AssertPublicHalOk(HttpResponseMessage response, string expectedMediaType)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(expectedMediaType, response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("public, max-age=60", response.Headers.CacheControl?.ToString());
        Assert.Contains("Accept", response.Headers.Vary, StringComparer.OrdinalIgnoreCase);
        Assert.NotNull(response.Headers.ETag);
        Assert.False(response.Headers.ETag.IsWeak);
    }

    private static void AssertDetailPayload(JsonElement item, string itemSelfHref, Guid sourceId)
    {
        Assert.True(Guid.TryParse(item.GetProperty("id").GetString(), out _));
        Assert.Equal("Article detail #0", item.GetProperty("title").GetString());
        Assert.Equal("Excerpt for detail #0", item.GetProperty("excerpt").GetString());
        Assert.Equal("en", item.GetProperty("language").GetString());
        Assert.False(item.TryGetProperty("_templates", out _));

        var links = item.GetProperty("_links");
        Assert.Equal(itemSelfHref, links.GetProperty("self").GetProperty("href").GetString());
        Assert.Equal("/v1/feed/items", links.GetProperty("collection").GetProperty("href").GetString());
        var original = links.GetProperty("original");
        Assert.Equal("https://feed.example.com/posts/detail-0", original.GetProperty("href").GetString());
        Assert.Equal("text/html", original.GetProperty("type").GetString());
        Assert.Equal("Article detail #0", original.GetProperty("title").GetString());

        var source = item.GetProperty("_embedded").GetProperty("source");
        Assert.Equal(sourceId.ToString("D"), source.GetProperty("id").GetString());
        Assert.Equal("Example Feed", source.GetProperty("name").GetString());
        Assert.Equal("https://feed.example.com/", source.GetProperty("siteUrl").GetString());
        Assert.Equal("https://feed.example.com/", source.GetProperty("_links").GetProperty("site").GetProperty("href").GetString());
        Assert.False(source.GetProperty("_links").TryGetProperty("self", out _));
    }

    private static void AssertStrictDescendingOrder(List<(DateTimeOffset ListedAt, Guid Id)> collected, int expectedCount)
    {
        Assert.Equal(expectedCount, collected.Count);
        Assert.Equal(expectedCount, collected.Select(static x => x.Id).Distinct().Count());
        for (var i = 1; i < collected.Count; i++)
        {
            var prev = collected[i - 1];
            var curr = collected[i];
            Assert.True(
                prev.ListedAt > curr.ListedAt || (prev.ListedAt == curr.ListedAt && prev.Id.CompareTo(curr.Id) > 0),
                $"Expected descending order at index {i}: ({prev.ListedAt:O}, {prev.Id}) before ({curr.ListedAt:O}, {curr.Id}).");
        }
    }

    private static async Task<string> GetFirstItemHrefAsync(
        HttpClient client,
        string listPath,
        string accept,
        CancellationToken token)
    {
        using var response = await SendHalGetAsync(client, listPath, accept, token).ConfigureAwait(false);
        AssertPublicHalOk(response, accept);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
        return doc.RootElement.GetProperty("_embedded").GetProperty("items")[0]
            .GetProperty("_links").GetProperty("self").GetProperty("href").GetString()!;
    }

    private static async Task AssertConditionalETagAsync(
        HttpClient client,
        string path,
        string accept,
        CancellationToken token)
    {
        using var initial = await SendHalGetAsync(client, path, accept, token).ConfigureAwait(false);
        AssertPublicHalOk(initial, accept);
        var etag = initial.Headers.ETag!;

        using var conditionalRequest = new HttpRequestMessage(HttpMethod.Get, path);
        conditionalRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
        conditionalRequest.Headers.IfNoneMatch.Add(etag);
        using var conditionalResponse = await client.SendAsync(conditionalRequest, token).ConfigureAwait(false);

        Assert.Equal(HttpStatusCode.NotModified, conditionalResponse.StatusCode);
        Assert.Empty(await conditionalResponse.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
        Assert.Equal(etag, conditionalResponse.Headers.ETag);
        Assert.Contains("Accept", conditionalResponse.Headers.Vary, StringComparer.OrdinalIgnoreCase);
    }

    private static async Task AssertNotAcceptableAsync(HttpClient client, string path, CancellationToken token)
    {
        using var response = await SendHalGetAsync(client, path, "text/html", token).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.NotAcceptable, response.StatusCode);
        Assert.Equal(Problems.MediaType, response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("Accept", response.Headers.Vary, StringComparer.OrdinalIgnoreCase);
    }

    private WebApplicationFactory<ApiHost> CreateFactory() =>
        new WebApplicationFactory<ApiHost>().WithWebHostBuilder(host =>
        {
            host.UseEnvironment("Development");
            host.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(platform.ConnectionSettings));
        });

    private async Task ResetFeedTablesAsync(CancellationToken token)
    {
        var dataSource = NpgsqlDataSource.Create(platform.Postgres);
        await using (dataSource.ConfigureAwait(false))
        {
            var command = dataSource.CreateCommand("TRUNCATE TABLE feed.items, feed.sources;");
            await using (command.ConfigureAwait(false))
            {
                await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
        }
    }

    private static async Task SeedFeedItemsAsync(
        IServiceProvider services,
        Guid sourceId,
        int count,
        DateTimeOffset baseTime,
        string prefix,
        CancellationToken token)
    {
        for (var i = 0; i < count; i++)
        {
            var timestamp = baseTime.AddMinutes(i / 2);
            var scope = services.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var unitOfWork = scope.ServiceProvider.GetRequiredService<UnitOfWork>();
                var store = scope.ServiceProvider.GetRequiredService<IFeedStore>();
                var processor = new FeedEntryDiscoveredProcessor(
                    store,
                    scope.ServiceProvider.GetRequiredService<IAfterCommit>(),
                    new FixedTimeProvider(timestamp));
                var integrationEvent = new FeedEntryDiscovered(
                    sourceId,
                    "example-feed",
                    "Example Feed",
                    new Uri("https://feed.example.com/"),
                    string.Create(CultureInfo.InvariantCulture, $"{prefix}-{i}"),
                    string.Create(CultureInfo.InvariantCulture, $"Article {prefix} #{i}"),
                    new Uri(string.Create(CultureInfo.InvariantCulture, $"https://feed.example.com/posts/{prefix}-{i}")),
                    string.Create(CultureInfo.InvariantCulture, $"Excerpt for {prefix} #{i}"),
                    "en",
                    timestamp,
                    string.Create(CultureInfo.InvariantCulture, $"hash-{prefix}-{i}"),
                    timestamp);

                await unitOfWork.ExecuteAsync(ct => processor.HandleAsync(integrationEvent, ct), token).ConfigureAwait(false);
            }
        }
    }

    private static Task<HttpResponseMessage> SendHalGetAsync(
        HttpClient client,
        string path,
        string accept,
        CancellationToken token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
        return client.SendAsync(request, token);
    }

    private static (DateTimeOffset ListedAt, Guid Id) ExtractOrderKey(JsonElement item) =>
        (item.GetProperty("listedAt").GetDateTimeOffset(), Guid.Parse(item.GetProperty("id").GetString()!));

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
