using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using AriadnevFeed.Api.Hypermedia;
using AriadnevFeed.Tests.Support;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace AriadnevFeed.Api.ContractTests;

public sealed class RepositoriesContractTests
{
    private const string ProblemSchema = "#/components/schemas/ProblemDetails";

    [Fact]
    public async Task TheRootAdvertisesTemplatedRankingsAndRepositoriesLinks()
    {
        var token = TestContext.Current.CancellationToken;
        await using var factory = new WebApplicationFactory<ApiHost>();
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(HalNegotiation.Hal));
        using var response = await client.SendAsync(request, token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        var links = document.RootElement.GetProperty("_links");

        var rankings = links.GetProperty("rankings");
        Assert.Equal("/v1/rankings/{period}{?cursor,limit}", rankings.GetProperty("href").GetString());
        Assert.True(rankings.GetProperty("templated").GetBoolean());

        var repositories = links.GetProperty("repositories");
        Assert.Equal("/v1/repositories/{owner}/{name}", repositories.GetProperty("href").GetString());
        Assert.True(repositories.GetProperty("templated").GetBoolean());
    }

    [Fact]
    public async Task TheRootAdvertisesTheRankingEventStreamAsLiveUpdates()
    {
        var token = TestContext.Current.CancellationToken;
        await using var factory = new WebApplicationFactory<ApiHost>();
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(HalNegotiation.HalForms));
        using var response = await client.SendAsync(request, token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        var liveUpdates = document.RootElement.GetProperty("_links").GetProperty("liveUpdates");
        Assert.Equal("/v1/rankings/events", liveUpdates.GetProperty("href").GetString());
        Assert.Equal("text/event-stream", liveUpdates.GetProperty("type").GetString());
        Assert.False(liveUpdates.TryGetProperty("templated", out _));
    }

    [Fact]
    public async Task OpenApiDeclaresTheRankingEventStreamAsTheOnlyEventStreamOperation()
    {
        using var document = await ReadContractAsync();
        var root = document.RootElement;
        AssertRequired(root.GetProperty("components").GetProperty("schemas"), "RootLinks", "liveUpdates");

        var operation = root.GetProperty("paths").GetProperty("/v1/rankings/events").GetProperty("get");
        Assert.Equal("getRankingEvents", operation.GetProperty("operationId").GetString());
        Assert.False(operation.TryGetProperty("security", out _));
        var parameter = Assert.Single(operation.GetProperty("parameters").EnumerateArray());
        Assert.Equal("Last-Event-ID", parameter.GetProperty("name").GetString());
        Assert.Equal("header", parameter.GetProperty("in").GetString());
        Assert.False(parameter.TryGetProperty("required", out var required) && required.GetBoolean());
        Assert.Equal("string", parameter.GetProperty("schema").GetProperty("type").GetString());
        Assert.Contains("rankings-published", operation.GetProperty("description").GetString(), StringComparison.Ordinal);

        var responses = operation.GetProperty("responses");
        var ok = responses.GetProperty("200");
        var content = Assert.Single(ok.GetProperty("content").EnumerateObject());
        Assert.Equal("text/event-stream", content.Name);
        Assert.Equal("string", content.Value.GetProperty("schema").GetProperty("type").GetString());
        Assert.Contains("Last-Event-ID", ok.GetProperty("description").GetString(), StringComparison.Ordinal);
        Assert.True(ok.GetProperty("headers").TryGetProperty("Cache-Control", out _));
        Assert.False(ok.GetProperty("headers").TryGetProperty("ETag", out _));
        Assert.False(responses.TryGetProperty("304", out _));

        foreach (var status in new[] { "400", "406", "429", "500", "503" })
        {
            Assert.Equal(ProblemSchema, responses.GetProperty(status).GetProperty("content").GetProperty(Problems.MediaType).GetProperty("schema").GetProperty("$ref").GetString());
        }

        Assert.Equal("integer", responses.GetProperty("503").GetProperty("headers").GetProperty("Retry-After").GetProperty("schema").GetProperty("type").GetString());

        // Every other operation keeps the HAL and Problem Details media types.
        var eventStreams = root.GetProperty("paths").EnumerateObject()
            .SelectMany(static path => path.Value.EnumerateObject().Select(method => (Path: path.Name, Operation: method.Value)))
            .Where(static entry => entry.Operation.GetProperty("responses").EnumerateObject()
                .Any(static response => response.Value.TryGetProperty("content", out var media) && media.TryGetProperty("text/event-stream", out _)))
            .Select(static entry => entry.Path)
            .ToArray();
        Assert.Equal(["/v1/rankings/events"], eventStreams);
    }

    [Fact]
    public async Task OpenApiDeclaresTheThreeCacheableOperations()
    {
        using var document = await ReadContractAsync();
        var paths = document.RootElement.GetProperty("paths");

        AssertOperation(paths, "/v1/rankings/{period}", "getRanking", "Ranking", ["period", "cursor", "limit"]);
        AssertOperation(paths, "/v1/repositories/{owner}/{name}", "getRepository", "Repository", ["owner", "name"]);
        AssertOperation(paths, "/v1/repositories/{owner}/{name}/star-history", "getStarHistory", "StarHistory", ["owner", "name", "cursor"]);

        var rankingParameters = Parameters(paths, "/v1/rankings/{period}");
        Assert.Equal(["day", "week", "month"], rankingParameters["period"].GetProperty("schema").GetProperty("enum").EnumerateArray().Select(static value => value.GetString()).ToArray());
        var limit = rankingParameters["limit"].GetProperty("schema");
        Assert.Equal(1, limit.GetProperty("minimum").GetInt32());
        Assert.Equal(100, limit.GetProperty("maximum").GetInt32());
        Assert.Equal(50, limit.GetProperty("default").GetInt32());
    }

    [Fact]
    public async Task OpenApiRequiresEveryPropertyAndLinkOfTheNewResources()
    {
        using var document = await ReadContractAsync();
        var schemas = document.RootElement.GetProperty("components").GetProperty("schemas");

        AssertRequired(schemas, "RootLinks", "rankings", "repositories");
        AssertRequired(schemas, "Ranking", "period", "asOf", "windowStart", "snapshotAt", "publishedAt", "eligibleCount", "trackedCount", "languages", "_links", "_embedded");
        AssertRequired(schemas, "RankingLinks", "self", "repository");
        AssertRequired(schemas, "RankingEntry", "rank", "previousRank", "gain", "growthPercent", "starsStart", "starsEnd", "_embedded");
        AssertRequired(schemas, "RepositorySummary", "fullName", "owner", "name", "description", "language", "topics", "stars", "gains", "trend", "trendEndsOn", "_links");
        AssertRequired(schemas, "RepositorySummaryLinks", "self", "original");
        AssertRequired(schemas, "RepositoryGains", "day", "week", "month");
        AssertRequired(
            schemas,
            "Repository",
            "fullName", "forks", "licence", "homepage", "trackedSince", "archived", "snapshotAt", "updatedAt",
            "weeklyRank", "weeklyRankHistory", "dailyNetChange", "_links", "_embedded");
        AssertRequired(schemas, "RepositoryLinks", "self", "starHistory", "rankings", "original");
        AssertRequired(schemas, "WeeklyRank", "current", "previous", "eligible");
        AssertRequired(schemas, "StarHistory", "fullName", "from", "to", "points", "trackedSince", "_links");
        AssertRequired(schemas, "StarHistoryLinks", "self");

        Assert.Equal(["day", "week", "month"], schemas.GetProperty("Ranking").GetProperty("properties").GetProperty("period").GetProperty("enum").EnumerateArray().Select(static value => value.GetString()).ToArray());
        Assert.Equal("#/components/schemas/Link", schemas.GetProperty("RankingLinks").GetProperty("properties").GetProperty("next").GetProperty("$ref").GetString());
        Assert.Equal("#/components/schemas/Link", schemas.GetProperty("StarHistoryLinks").GetProperty("properties").GetProperty("previous").GetProperty("$ref").GetString());
        Assert.DoesNotContain("next", RequiredOf(schemas, "RankingLinks"), StringComparer.Ordinal);
        Assert.DoesNotContain("previous", RequiredOf(schemas, "StarHistoryLinks"), StringComparer.Ordinal);
    }

    private static async Task<JsonDocument> ReadContractAsync()
    {
        var committed = await File.ReadAllBytesAsync(
            Path.Combine(RepositoryRoot.Find(), "api", "openapi", "v1.json"),
            TestContext.Current.CancellationToken).ConfigureAwait(false);
        return JsonDocument.Parse(committed);
    }

    private static void AssertOperation(JsonElement paths, string path, string operationId, string schema, string[] parameters)
    {
        var operation = paths.GetProperty(path).GetProperty("get");
        Assert.Equal(operationId, operation.GetProperty("operationId").GetString());
        Assert.False(operation.TryGetProperty("security", out _));

        var responses = operation.GetProperty("responses");
        var ok = responses.GetProperty("200");
        foreach (var mediaType in new[] { HalNegotiation.HalForms, HalNegotiation.Hal })
        {
            Assert.Equal($"#/components/schemas/{schema}", ok.GetProperty("content").GetProperty(mediaType).GetProperty("schema").GetProperty("$ref").GetString());
        }

        foreach (var header in new[] { "ETag", "Cache-Control", "Vary" })
        {
            Assert.True(ok.GetProperty("headers").TryGetProperty(header, out _));
            Assert.True(responses.GetProperty("304").GetProperty("headers").TryGetProperty(header, out _));
        }

        foreach (var status in new[] { "400", "404", "406", "429", "500" })
        {
            Assert.Equal(ProblemSchema, responses.GetProperty(status).GetProperty("content").GetProperty(Problems.MediaType).GetProperty("schema").GetProperty("$ref").GetString());
        }

        var declared = Parameters(paths, path);
        Assert.Equal(parameters.Order(StringComparer.Ordinal), declared.Keys.Order(StringComparer.Ordinal));
        Assert.All(declared.Values, parameter => Assert.False(string.IsNullOrWhiteSpace(parameter.GetProperty("description").GetString())));
    }

    private static Dictionary<string, JsonElement> Parameters(JsonElement paths, string path) =>
        paths.GetProperty(path).GetProperty("get").GetProperty("parameters").EnumerateArray()
            .ToDictionary(static parameter => parameter.GetProperty("name").GetString()!, StringComparer.Ordinal);

    private static string[] RequiredOf(JsonElement schemas, string schema) =>
        [.. schemas.GetProperty(schema).GetProperty("required").EnumerateArray().Select(static item => item.GetString()!)];

    private static void AssertRequired(JsonElement schemas, string schema, params string[] properties)
    {
        var required = RequiredOf(schemas, schema);
        foreach (var property in properties)
        {
            Assert.Contains(property, required, StringComparer.Ordinal);
        }
    }
}
