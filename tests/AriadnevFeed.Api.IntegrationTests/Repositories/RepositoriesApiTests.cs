using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using AriadnevFeed.Api.Hypermedia;
using AriadnevFeed.Api.Repositories;
using AriadnevFeed.Application;
using AriadnevFeed.Application.Repositories;
using AriadnevFeed.Application.Repositories.Queries;
using AriadnevFeed.Domain.Repositories;
using AriadnevFeed.Infrastructure.Persistence;
using AriadnevFeed.Infrastructure.Platform;
using AriadnevFeed.Infrastructure.Repositories;
using AriadnevFeed.Tests.Support;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace AriadnevFeed.Api.IntegrationTests.Repositories;

/// <summary>
/// The rankings, repository and star-history resources over real PostgreSQL, seeded through the stores and the
/// ranking command the Ingestion host uses.
/// </summary>
public sealed class RepositoriesApiTests(PlatformContainers platform) : IClassFixture<PlatformContainers>, IAsyncLifetime
{
    private const int Tracked = 120;
    private const int HistoryDays = 30;
    private const string Owner = "acme";

    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);

    // Every time the seed writes comes from Today, so a run that crosses midnight UTC still sees one day.
    private static readonly DateTimeOffset Now = new(Today.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);

    // Repository i gains i + 1 stars a day; i % 4 picks Rust, Go, TypeScript or none, and odd ones share a topic.
    private static readonly string[] LanguagesByGain = ["TypeScript", "Go", "Rust"];
    private static readonly string[] RelatedToTheTopRepository = ["repo-117", "repo-115", "repo-113", "repo-111"];
    private static readonly int[] PlacesAfterTheGoneLeader = [2, 3];
    private static readonly int[] PlacesAroundTheExcludedThird = [1, 2, 4];
    private static readonly string[] RelatedWithoutTheExcluded = ["repo-115", "repo-113", "repo-111", "repo-109"];

    private WebApplicationFactory<ApiHost> _factory = null!;
    private HttpClient _client = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync()
    {
        _factory = new WebApplicationFactory<ApiHost>().WithWebHostBuilder(host =>
        {
            host.UseEnvironment("Development");
            host.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(platform.ConnectionSettings));
        });
        _client = _factory.CreateClient();
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync().ConfigureAwait(false);
    }

    [Fact]
    public async Task ARankingBeforeItsFirstPublicationAnswersRankingNotPublished()
    {
        await using var seed = await Seeder.CreateAsync(platform);

        using var response = await GetAsync("/v1/rankings/week");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(Problems.MediaType, response.Content.Headers.ContentType?.MediaType);
        using var problem = await ReadJsonAsync(response);
        Assert.Equal(Problems.RankingNotPublishedType, problem.RootElement.GetProperty("type").GetString());
        Assert.Equal(404, problem.RootElement.GetProperty("status").GetInt32());
    }

    [Fact]
    public async Task TheRankingPagesThroughTheFirstHundredPlacesOfOneRun()
    {
        await using var seed = await Seeder.CreateAsync(platform);
        await seed.SeedStandardAsync();

        using var first = await GetAsync("/v1/rankings/week");
        AssertCacheable(first, HalNegotiation.HalForms, "public, max-age=300");
        using var firstPage = await ReadJsonAsync(first);
        var root = firstPage.RootElement;
        Assert.Equal("week", root.GetProperty("period").GetString());
        Assert.Equal(Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), root.GetProperty("asOf").GetString());
        Assert.Equal(Today.AddDays(-7).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), root.GetProperty("windowStart").GetString());
        Assert.Equal(Tracked, root.GetProperty("eligibleCount").GetInt32());
        Assert.Equal(Tracked, root.GetProperty("trackedCount").GetInt32());
        Assert.Equal(JsonValueKind.String, root.GetProperty("snapshotAt").ValueKind);
        Assert.Equal(
            LanguagesByGain,
            root.GetProperty("languages").EnumerateArray().Select(item => item.GetProperty("language").GetString()).ToArray());
        Assert.Equal("/v1/rankings/week?limit=50", Href(root, "self"));
        Assert.Equal("/v1/repositories/{owner}/{name}", Href(root, "repository"));

        var entries = root.GetProperty("_embedded").GetProperty("entries");
        Assert.Equal(50, entries.GetArrayLength());
        var top = entries[0];
        Assert.Equal(1, top.GetProperty("rank").GetInt32());
        Assert.Equal(1, top.GetProperty("previousRank").GetInt32());
        Assert.Equal(7 * Tracked, top.GetProperty("gain").GetInt32());
        var repository = top.GetProperty("_embedded").GetProperty("repository");
        Assert.Equal($"{Owner}/repo-{Tracked - 1}", repository.GetProperty("fullName").GetString());
        Assert.Equal(90, repository.GetProperty("trend").GetArrayLength());
        Assert.Equal(Tracked, repository.GetProperty("gains").GetProperty("day").GetInt32());
        Assert.Equal(30 * Tracked, repository.GetProperty("gains").GetProperty("month").GetInt32());
        Assert.Equal($"/v1/repositories/{Owner}/repo-{Tracked - 1}", Href(repository, "self"));

        var next = Href(root, "next");
        using var second = await GetAsync(next);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        using var secondPage = await ReadJsonAsync(second);
        var secondEntries = secondPage.RootElement.GetProperty("_embedded").GetProperty("entries");
        Assert.Equal(next, Href(secondPage.RootElement, "self"));
        Assert.Equal(Enumerable.Range(51, 50), secondEntries.EnumerateArray().Select(entry => entry.GetProperty("rank").GetInt32()));
        Assert.False(secondPage.RootElement.GetProperty("_links").TryGetProperty("next", out _));

    }

    [Fact]
    public async Task AFullPageReachesTheHundredthPlaceAndACursorStaysOnItsRun()
    {
        await using var seed = await Seeder.CreateAsync(platform);
        await seed.SeedStandardAsync();

        using var full = await GetAsync("/v1/rankings/day?limit=100");
        using var fullPage = await ReadJsonAsync(full);
        Assert.Equal(100, fullPage.RootElement.GetProperty("_embedded").GetProperty("entries").GetArrayLength());
        Assert.False(fullPage.RootElement.GetProperty("_links").TryGetProperty("next", out _));

        using var first = await GetAsync("/v1/rankings/day?limit=10");
        using var firstPage = await ReadJsonAsync(first);
        var next = Href(firstPage.RootElement, "next");
        await seed.PublishAsync(Today.AddDays(1));

        using var latest = await GetAsync("/v1/rankings/day?limit=10");
        using var latestPage = await ReadJsonAsync(latest);
        Assert.Equal(Today.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), latestPage.RootElement.GetProperty("asOf").GetString());
        using var pinned = await GetAsync(next);
        using var pinnedPage = await ReadJsonAsync(pinned);
        Assert.Equal(Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), pinnedPage.RootElement.GetProperty("asOf").GetString());
        Assert.Equal(11, pinnedPage.RootElement.GetProperty("_embedded").GetProperty("entries")[0].GetProperty("rank").GetInt32());
    }

    [Theory]
    [InlineData("/v1/rankings/year", "period")]
    [InlineData("/v1/rankings/Week", "period")]
    [InlineData("/v1/rankings/week?limit=0", "limit")]
    [InlineData("/v1/rankings/week?limit=101", "limit")]
    [InlineData("/v1/rankings/week?limit=ten", "limit")]
    [InlineData("/v1/rankings/week?limit=5&limit=6", "limit")]
    [InlineData("/v1/rankings/week?cursor=tampered", "cursor")]
    [InlineData("/v1/rankings/week?cursor=", "cursor")]
    [InlineData("/v1/repositories/-acme/repo-1", "owner")]
    [InlineData("/v1/repositories/acme/repo%201", "name")]
    [InlineData("/v1/repositories/-acme/repo-1/star-history", "owner")]
    [InlineData("/v1/repositories/acme/repo%201/star-history", "name")]
    [InlineData("/v1/repositories/acme/repo-1/star-history?cursor=tampered", "cursor")]
    public async Task MalformedParametersAnswerBadRequestProblems(string path, string field)
    {
        await using var seed = await Seeder.CreateAsync(platform);
        await seed.SeedStandardAsync();

        using var response = await GetAsync(path);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(Problems.MediaType, response.Content.Headers.ContentType?.MediaType);
        using var problem = await ReadJsonAsync(response);
        var errors = problem.RootElement.GetProperty("errors");
        Assert.Equal(field, Assert.Single(errors.EnumerateObject()).Name);
    }

    [Fact]
    public async Task AnInvalidOwnerAndNameAreReportedEachUnderItsOwnField()
    {
        using var response = await GetAsync("/v1/repositories/-acme/repo%201");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var problem = await ReadJsonAsync(response);
        var errors = problem.RootElement.GetProperty("errors");
        Assert.True(errors.TryGetProperty("owner", out _));
        Assert.True(errors.TryGetProperty("name", out _));
    }

    [Fact]
    public async Task ACursorOfAnotherPeriodIsRejected()
    {
        await using var seed = await Seeder.CreateAsync(platform);
        await seed.SeedStandardAsync();
        using var week = await GetAsync("/v1/rankings/week");
        using var weekPage = await ReadJsonAsync(week);
        var cursor = Href(weekPage.RootElement, "next").Split("cursor=")[1].Split('&')[0];

        using var crossed = await GetAsync($"/v1/rankings/day?cursor={cursor}");
        Assert.Equal(HttpStatusCode.BadRequest, crossed.StatusCode);
        using var problem = await ReadJsonAsync(crossed);
        Assert.Equal("Invalid cursor", problem.RootElement.GetProperty("title").GetString());
    }

    [Fact]
    public async Task AWellFormedCursorPastTheReachablePlacesOrOfAnUnpublishedRunIsRejected()
    {
        await using var seed = await Seeder.CreateAsync(platform);
        await seed.SeedStandardAsync();
        using var week = await GetAsync("/v1/rankings/week");
        using var weekPage = await ReadJsonAsync(week);
        var issued = Href(weekPage.RootElement, "next").Split("cursor=")[1].Split('&')[0];
        Assert.True(RepositoryCursors.TryDecodeRanking(issued, out var position));

        foreach (var cursor in new[]
                 {
                     RepositoryCursors.EncodeRanking(position! with { Rank = 100 }),
                     RepositoryCursors.EncodeRanking(position with { Rank = int.MaxValue }),
                     RepositoryCursors.EncodeRanking(new RankingPosition(Guid.CreateVersion7(), 10)),
                 })
        {
            using var response = await GetAsync($"/v1/rankings/week?cursor={cursor}");
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(Problems.MediaType, response.Content.Headers.ContentType?.MediaType);
            using var problem = await ReadJsonAsync(response);
            Assert.Equal("Invalid cursor", problem.RootElement.GetProperty("title").GetString());
            Assert.True(problem.RootElement.GetProperty("errors").TryGetProperty("cursor", out _));
        }

        // A cursor on the ninety-ninth place still answers: the hundredth place follows it.
        using var last = await GetAsync($"/v1/rankings/week?cursor={RepositoryCursors.EncodeRanking(position! with { Rank = 99 })}");
        Assert.Equal(HttpStatusCode.OK, last.StatusCode);
    }

    [Fact]
    public async Task ARepositoryCarriesItsFiguresPlaceAndRelatedRepositories()
    {
        await using var seed = await Seeder.CreateAsync(platform);
        await seed.SeedStandardAsync();

        using var response = await GetAsync($"/v1/repositories/{Owner.ToUpperInvariant()}/REPO-119", HalNegotiation.Hal);
        AssertCacheable(response, HalNegotiation.Hal, "public, max-age=300");
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;
        Assert.Equal($"{Owner}/repo-119", root.GetProperty("fullName").GetString());
        Assert.Equal($"/v1/repositories/{Owner}/repo-119", Href(root, "self"));
        Assert.Equal($"/v1/repositories/{Owner}/repo-119/star-history", Href(root, "starHistory"));
        Assert.Equal("/v1/rankings/{period}{?cursor,limit}", Href(root, "rankings"));
        Assert.Equal($"https://github.com/{Owner}/repo-119", Href(root, "original"));
        Assert.Equal("MIT", root.GetProperty("licence").GetString());
        Assert.Equal(Today.AddDays(-HistoryDays).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), root.GetProperty("trackedSince").GetString());

        var weeklyRank = root.GetProperty("weeklyRank");
        Assert.Equal(1, weeklyRank.GetProperty("current").GetInt32());
        Assert.Equal(1, weeklyRank.GetProperty("previous").GetInt32());
        Assert.Equal(Tracked, weeklyRank.GetProperty("eligible").GetInt32());
        var history = root.GetProperty("weeklyRankHistory").EnumerateArray().ToArray();
        Assert.Equal(30, history.Length);
        Assert.Equal(1, history[^1].GetInt32());
        Assert.Equal(1, history[^2].GetInt32());
        Assert.Equal(JsonValueKind.Null, history[0].ValueKind);

        var netChange = root.GetProperty("dailyNetChange").EnumerateArray().ToArray();
        Assert.Equal(30, netChange.Length);
        Assert.All(netChange, day => Assert.Equal(Tracked, day.GetInt32()));
        var trend = root.GetProperty("trend").EnumerateArray().ToArray();
        Assert.Equal(90, trend.Length);
        Assert.Equal(JsonValueKind.Null, trend[0].ValueKind);
        Assert.Equal(Seeder.StarsOn(119, 0), trend[^1].GetInt32());

        var related = root.GetProperty("_embedded").GetProperty("related").EnumerateArray().ToArray();
        Assert.Equal(4, related.Length);
        Assert.Equal(
            RelatedToTheTopRepository,
            related.Select(item => item.GetProperty("name").GetString()).ToArray());
        Assert.All(related, item => Assert.Equal(90, item.GetProperty("trend").GetArrayLength()));
    }

    [Fact]
    public async Task AFormerNameAnswersWithTheCanonicalResourceAndUnknownOrGoneAnswerNotFound()
    {
        await using var seed = await Seeder.CreateAsync(platform);
        await seed.SeedStandardAsync();
        await seed.RenameAsync(5, "renamed-five");
        await seed.MarkGoneAsync(119);

        using var alias = await GetAsync($"/v1/repositories/{Owner}/repo-5");
        Assert.Equal(HttpStatusCode.OK, alias.StatusCode);
        using var aliasDocument = await ReadJsonAsync(alias);
        Assert.Equal($"/v1/repositories/{Owner}/renamed-five", Href(aliasDocument.RootElement, "self"));
        Assert.Equal($"{Owner}/renamed-five", aliasDocument.RootElement.GetProperty("fullName").GetString());

        foreach (var path in new[] { $"/v1/repositories/{Owner}/repo-119", $"/v1/repositories/{Owner}/missing", $"/v1/repositories/{Owner}/repo-119/star-history" })
        {
            using var response = await GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal(Problems.MediaType, response.Content.Headers.ContentType?.MediaType);
        }

        // A gone repository leaves the ranking; the places of the others are kept.
        using var ranking = await GetAsync("/v1/rankings/week?limit=2");
        using var rankingDocument = await ReadJsonAsync(ranking);
        var entries = rankingDocument.RootElement.GetProperty("_embedded").GetProperty("entries");
        Assert.Equal(PlacesAfterTheGoneLeader, entries.EnumerateArray().Select(entry => entry.GetProperty("rank").GetInt32()).ToArray());
    }

    [Fact]
    public async Task AnExcludedRepositoryIsHiddenWhileTheOthersKeepTheirPlaces()
    {
        await using var seed = await Seeder.CreateAsync(platform);
        await seed.SeedStandardAsync();
        var goBefore = await LanguageGainAsync("Go");
        await seed.ExcludeAsync(117);

        foreach (var path in new[] { $"/v1/repositories/{Owner}/repo-117", $"/v1/repositories/{Owner}/repo-117/star-history" })
        {
            using var response = await GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal(Problems.MediaType, response.Content.Headers.ContentType?.MediaType);
        }

        using var leader = await GetAsync($"/v1/repositories/{Owner}/repo-119");
        using var leaderDocument = await ReadJsonAsync(leader);
        Assert.Equal(
            RelatedWithoutTheExcluded,
            leaderDocument.RootElement.GetProperty("_embedded").GetProperty("related").EnumerateArray()
                .Select(item => item.GetProperty("name").GetString()).ToArray());

        using var ranking = await GetAsync("/v1/rankings/week?limit=3");
        using var rankingDocument = await ReadJsonAsync(ranking);
        var entries = rankingDocument.RootElement.GetProperty("_embedded").GetProperty("entries");
        Assert.Equal(PlacesAroundTheExcludedThird, entries.EnumerateArray().Select(entry => entry.GetProperty("rank").GetInt32()).ToArray());
        Assert.DoesNotContain(
            entries.EnumerateArray(),
            entry => string.Equals(
                entry.GetProperty("_embedded").GetProperty("repository").GetProperty("name").GetString(),
                "repo-117",
                StringComparison.Ordinal));

        // Repository i gains i + 1 stars a day, so the excluded Go repository took 7 * 118 stars out of Go's week.
        Assert.Equal(goBefore - (7 * 118), await LanguageGainAsync("Go"));
    }

    [Fact]
    public async Task AStarHistoryCursorOutsideTheRepositoryHistoryIsRejected()
    {
        await using var seed = await Seeder.CreateAsync(platform);
        await seed.SeedStandardAsync();
        var path = $"/v1/repositories/{Owner}/repo-0/star-history";

        foreach (var end in new[] { Today.AddDays(1), DateOnly.MaxValue, Today.AddDays(-HistoryDays - 1), DateOnly.MinValue })
        {
            using var response = await GetAsync($"{path}?cursor={RepositoryCursors.EncodeStarHistory(end)}");
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(Problems.MediaType, response.Content.Headers.ContentType?.MediaType);
            using var problem = await ReadJsonAsync(response);
            Assert.Equal("Invalid cursor", problem.RootElement.GetProperty("title").GetString());
            Assert.True(problem.RootElement.GetProperty("errors").TryGetProperty("cursor", out _));
        }

        foreach (var end in new[] { Today, Today.AddDays(-HistoryDays) })
        {
            using var response = await GetAsync($"{path}?cursor={RepositoryCursors.EncodeStarHistory(end)}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
    }

    [Fact]
    public async Task TheStarHistoryWalksBackThroughOlderWindows()
    {
        await using var seed = await Seeder.CreateAsync(platform);
        await seed.SeedStandardAsync();
        var oldDay = Today.AddDays(-400);
        await seed.AddOldCountAsync(0, oldDay, stars: 3);

        using var response = await GetAsync($"/v1/repositories/{Owner}/repo-0/star-history");
        AssertCacheable(response, HalNegotiation.HalForms, "public, max-age=3600");
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;
        Assert.Equal($"{Owner}/repo-0", root.GetProperty("fullName").GetString());
        Assert.Equal(Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), root.GetProperty("to").GetString());
        Assert.Equal(Today.AddDays(-365).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), root.GetProperty("from").GetString());
        var points = root.GetProperty("points").EnumerateArray().ToArray();
        Assert.Equal(HistoryDays + 1, points.Length);
        Assert.Equal(Today.AddDays(-HistoryDays).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), points[0].GetProperty("date").GetString());

        var previous = Href(root, "previous");
        using var older = await GetAsync(previous);
        Assert.Equal(HttpStatusCode.OK, older.StatusCode);
        using var olderDocument = await ReadJsonAsync(older);
        Assert.Equal(previous, Href(olderDocument.RootElement, "self"));
        Assert.Equal(oldDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), olderDocument.RootElement.GetProperty("to").GetString());
        var olderPoint = Assert.Single(olderDocument.RootElement.GetProperty("points").EnumerateArray());
        Assert.Equal(3, olderPoint.GetProperty("stars").GetInt32());
        Assert.False(olderDocument.RootElement.GetProperty("_links").TryGetProperty("previous", out _));
    }

    [Fact]
    public async Task EveryResourceNegotiatesRevalidatesAndRefusesOtherMediaTypes()
    {
        await using var seed = await Seeder.CreateAsync(platform);
        await seed.SeedStandardAsync();

        foreach (var path in new[] { "/v1/rankings/month?limit=10", $"/v1/repositories/{Owner}/repo-3", $"/v1/repositories/{Owner}/repo-3/star-history" })
        {
            foreach (var mediaType in new[] { HalNegotiation.HalForms, HalNegotiation.Hal })
            {
                using var initial = await GetAsync(path, mediaType);
                Assert.Equal(HttpStatusCode.OK, initial.StatusCode);
                Assert.Equal(mediaType, initial.Content.Headers.ContentType?.MediaType);
                var etag = initial.Headers.ETag;
                Assert.NotNull(etag);
                Assert.False(etag.IsWeak);

                using var conditional = new HttpRequestMessage(HttpMethod.Get, path);
                conditional.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(mediaType));
                conditional.Headers.IfNoneMatch.Add(etag);
                using var notModified = await _client.SendAsync(conditional, Token);
                Assert.Equal(HttpStatusCode.NotModified, notModified.StatusCode);
                Assert.Equal(etag, notModified.Headers.ETag);
                Assert.Empty(await notModified.Content.ReadAsByteArrayAsync(Token));
            }

            using var refused = await GetAsync(path, "text/html");
            Assert.Equal(HttpStatusCode.NotAcceptable, refused.StatusCode);
            Assert.Equal(Problems.MediaType, refused.Content.Headers.ContentType?.MediaType);
        }
    }

    [Fact]
    public async Task EachResourceCostsAFixedNumberOfSqlCommandsWhateverThePageSize()
    {
        await using var seed = await Seeder.CreateAsync(platform);
        await seed.SeedStandardAsync();
        using var commands = new SqlCommandCounter();

        Assert.Equal(4, await commands.CountAsync(_client, "/v1/rankings/week?limit=100"));
        Assert.Equal(4, await commands.CountAsync(_client, "/v1/rankings/week?limit=3"));
        Assert.Equal(4, await commands.CountAsync(_client, $"/v1/repositories/{Owner}/repo-60"));
        Assert.Equal(2, await commands.CountAsync(_client, $"/v1/repositories/{Owner}/repo-60/star-history"));
    }

    private async Task<long> LanguageGainAsync(string language)
    {
        using var response = await GetAsync("/v1/rankings/week?limit=1").ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = await ReadJsonAsync(response).ConfigureAwait(false);
        return document.RootElement.GetProperty("languages").EnumerateArray()
            .Single(item => string.Equals(item.GetProperty("language").GetString(), language, StringComparison.Ordinal))
            .GetProperty("gain").GetInt64();
    }

    private static void AssertCacheable(HttpResponseMessage response, string mediaType, string cacheControl)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(mediaType, response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(cacheControl, response.Headers.CacheControl?.ToString());
        Assert.Contains("Accept", response.Headers.Vary, StringComparer.OrdinalIgnoreCase);
        Assert.NotNull(response.Headers.ETag);
        Assert.False(response.Headers.ETag.IsWeak);
    }

    private static string Href(JsonElement resource, string relation) =>
        resource.GetProperty("_links").GetProperty(relation).GetProperty("href").GetString()!;

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync(Token).ConfigureAwait(false));

    private async Task<HttpResponseMessage> GetAsync(string path, string mediaType = HalNegotiation.HalForms)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(mediaType));
        return await _client.SendAsync(request, Token).ConfigureAwait(false);
    }

    /// <summary>
    /// Counts the Npgsql commands of one request: the request carries its own trace, and every command it runs
    /// is traced under it.
    /// </summary>
    private sealed class SqlCommandCounter : IDisposable
    {
        private readonly ConcurrentBag<ActivityTraceId> _commands = [];
        private readonly ActivityListener _listener;

        public SqlCommandCounter()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name is "Npgsql" or "Microsoft.AspNetCore",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity =>
                {
                    if (string.Equals(activity.Source.Name, "Npgsql", StringComparison.Ordinal) &&
                        activity.Kind == ActivityKind.Client)
                    {
                        _commands.Add(activity.TraceId);
                    }
                },
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public async Task<int> CountAsync(HttpClient client, string path)
        {
            var traceId = ActivityTraceId.CreateRandom();
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(HalNegotiation.HalForms));
            request.Headers.Add("traceparent", $"00-{traceId.ToHexString()}-{ActivitySpanId.CreateRandom().ToHexString()}-01");
            using var response = await client.SendAsync(request, Token).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return _commands.Count(id => id == traceId);
        }

        public void Dispose() => _listener.Dispose();
    }

    /// <summary>
    /// Writes repositories, daily counts and published rankings through the Repositories stores and the ranking
    /// command. Repository <c>i</c> gains <c>i + 1</c> stars a day, so the places are known in advance.
    /// </summary>
    private sealed class Seeder : IAsyncDisposable
    {
        private static readonly string?[] Languages = ["Rust", "Go", "TypeScript", null];

        private readonly ServiceProvider _services;
        private readonly Guid[] _ids = [.. Enumerable.Range(0, Tracked).Select(_ => Guid.CreateVersion7())];

        private Seeder(ServiceProvider services) => _services = services;

        public static int StarsOn(int index, int daysAgo) => 1000 + ((index + 1) * (HistoryDays - daysAgo));

        public static async Task<Seeder> CreateAsync(PlatformContainers platform)
        {
            var dataSource = NpgsqlDataSource.Create(platform.Postgres);
            await using (dataSource.ConfigureAwait(false))
            {
                var command = dataSource.CreateCommand(
                    """
                    TRUNCATE repositories.ranking_entries, repositories.ranking_runs, repositories.ranking_publications,
                        repositories.star_snapshots, repositories.repository_aliases, repositories.job_runs,
                        repositories.repositories
                    """);
                await using (command.ConfigureAwait(false))
                {
                    await command.ExecuteNonQueryAsync(Token).ConfigureAwait(false);
                }
            }

            var configuration = new ConfigurationBuilder().AddInMemoryCollection(platform.ConnectionSettings).Build();
            var services = new ServiceCollection()
                .AddSingleton<IConfiguration>(configuration)
                .AddLogging()
                .AddPlatform()
                .AddRepositoriesModule()
                .AddRepositoriesCollection()
                .BuildServiceProvider();
            var seeder = new Seeder(services);
            Assert.Empty(await services.GetRequiredService<IPartitionMaintenance>()
                .EnsureAsync(Today.AddDays(-400), Today.AddDays(1), Token).ConfigureAwait(false));
            return seeder;
        }

        public async Task SeedStandardAsync()
        {
            var trackedFrom = new DateTimeOffset(Today.AddDays(-HistoryDays).ToDateTime(new TimeOnly(1, 0)), TimeSpan.Zero);
            await InUnitOfWorkAsync(async (store, token) =>
            {
                for (var index = 0; index < Tracked; index++)
                {
                    await store.AddAsync(
                        TrackedRepository.Track(_ids[index], $"R_{index}", Metadata(index, $"repo-{index}", StarsOn(index, 0)), DiscoverySource.Seed, trackedFrom),
                        token).ConfigureAwait(false);
                }

                var counts = new List<StarCount>();
                for (var daysAgo = HistoryDays; daysAgo >= 0; daysAgo--)
                {
                    var day = Today.AddDays(-daysAgo);
                    var capturedAt = new DateTimeOffset(day.ToDateTime(new TimeOnly(1, 0)), TimeSpan.Zero);
                    counts.AddRange(Enumerable.Range(0, Tracked)
                        .Select(index => new StarCount(_ids[index], day, capturedAt, StarsOn(index, daysAgo), 7)));
                }

                await store.AddSnapshotsAsync(counts, token).ConfigureAwait(false);
                for (var index = 0; index < Tracked; index++)
                {
                    await store.RecordReadingAsync(
                        _ids[index], Metadata(index, $"repo-{index}", StarsOn(index, 0)), Today, trackedFrom.AddDays(HistoryDays), token).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);

            for (var daysAgo = GetRepositoryWeeks; daysAgo >= 0; daysAgo--)
            {
                await PublishAsync(Today.AddDays(-daysAgo)).ConfigureAwait(false);
            }
        }

        public async Task PublishAsync(DateOnly asOf)
        {
            if (asOf > Today)
            {
                var capturedAt = new DateTimeOffset(asOf.ToDateTime(new TimeOnly(1, 0)), TimeSpan.Zero);
                await InUnitOfWorkAsync((store, token) => store.AddSnapshotsAsync(
                    [.. Enumerable.Range(0, Tracked).Select(index => new StarCount(_ids[index], asOf, capturedAt, StarsOn(index, -1), 7))],
                    token)).ConfigureAwait(false);
            }

            var scope = _services.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                await scope.ServiceProvider.GetRequiredService<Dispatcher>().SendAsync(
                    new ComputeRankings(asOf, Now, Late: false, new HashSet<string>(StringComparer.Ordinal)),
                    Token).ConfigureAwait(false);
            }
        }

        public Task RenameAsync(int index, string name) =>
            InUnitOfWorkAsync((store, token) => store.RecordReadingAsync(
                _ids[index], Metadata(index, name, StarsOn(index, 0)), Today, Now, token));

        public Task MarkGoneAsync(int index) =>
            InUnitOfWorkAsync((store, token) => store.MarkGoneAsync(_ids[index], Now, token));

        public Task ExcludeAsync(int index) =>
            InUnitOfWorkAsync((store, token) => store.ExcludeByIdAsync([_ids[index]], Now, token));

        public Task AddOldCountAsync(int index, DateOnly day, int stars) =>
            InUnitOfWorkAsync((store, token) => store.AddSnapshotsAsync(
                [new StarCount(_ids[index], day, new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), stars, 1)],
                token));

        public ValueTask DisposeAsync() => _services.DisposeAsync();

        /// <summary>Two days of week rankings, so the latest place has a previous one.</summary>
        private const int GetRepositoryWeeks = 1;

        private static RepositoryMetadata Metadata(int index, string name, int stars) =>
            new(
                RepositoryFullName.Create(Owner, name),
                $"Repository number {index}",
                Languages[index % Languages.Length],
                index % 2 == 1 ? ["cli"] : ["web"],
                "MIT",
                Homepage: null,
                IsFork: false,
                IsArchived: false,
                stars,
                Forks: 7,
                new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));

        private async Task InUnitOfWorkAsync(Func<IRepositoryStore, CancellationToken, Task> action)
        {
            var scope = _services.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var store = scope.ServiceProvider.GetRequiredService<IRepositoryStore>();
                await scope.ServiceProvider.GetRequiredService<UnitOfWork>()
                    .ExecuteAsync(token => action(store, token), Token)
                    .ConfigureAwait(false);
            }
        }
    }
}
