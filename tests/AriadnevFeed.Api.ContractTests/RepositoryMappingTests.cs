using System.Text.Json;
using AriadnevFeed.Api.Hypermedia;
using AriadnevFeed.Api.Repositories;
using AriadnevFeed.Application.Repositories.Queries;
using AriadnevFeed.Domain.Repositories;
using Xunit;

namespace AriadnevFeed.Api.ContractTests;

public sealed class RepositoryMappingTests
{
    private static readonly JsonSerializerOptions HalJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new ResourceConverter(includeTemplates: false) },
    };

    private static readonly RepositoryPaths Paths = new(
        (owner, name) => $"/v1/repositories/{owner}/{name}",
        (owner, name) => $"/v1/repositories/{owner}/{name}/star-history",
        period => $"/v1/rankings/{period}",
        "/v1/rankings/{period}{?cursor,limit}",
        "/v1/repositories/{owner}/{name}");

    private static readonly DateTimeOffset PublishedAt = new(2026, 12, 15, 1, 30, 0, TimeSpan.Zero);

    [Fact]
    public void AnUntrackedSummaryKeepsEveryFigurePresentAsNull()
    {
        var summary = RepositoryMapping.ToSummary(Summary("octo", "hello.js", trend: null), Paths);

        using var json = Serialize(summary);
        var root = json.RootElement;
        Assert.Equal("octo/hello.js", root.GetProperty("fullName").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("description").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("language").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("trend").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("trendEndsOn").ValueKind);
        foreach (var period in new[] { "day", "week", "month" })
        {
            Assert.Equal(JsonValueKind.Null, root.GetProperty("gains").GetProperty(period).ValueKind);
        }

        Assert.Equal("/v1/repositories/octo/hello.js", root.GetProperty("_links").GetProperty("self").GetProperty("href").GetString());
        var original = root.GetProperty("_links").GetProperty("original");
        Assert.Equal("https://github.com/octo/hello.js", original.GetProperty("href").GetString());
        Assert.Equal("text/html", original.GetProperty("type").GetString());
    }

    [Fact]
    public void ARankingCarriesItsEntriesLanguagesAndAnOpaqueNextLink()
    {
        var runId = Guid.CreateVersion7();
        var page = new RankingPage(
            new RankingView(
                RankingPeriod.Week,
                new DateOnly(2026, 12, 15),
                new DateOnly(2026, 12, 8),
                SnapshotAt: null,
                PublishedAt,
                EligibleCount: 640,
                TrackedCount: 900,
                [new LanguageGain("Rust", 1200)]),
            [
                new RankingEntryView(1, PreviousRank: null, 300, GrowthRatio: null, 0, 300, Summary("a", "one", Trend(5))),
                new RankingEntryView(2, PreviousRank: 4, 140, 0.21212121m, 660, 800, Summary("b", "two", Trend(7))),
            ],
            new RankingPosition(runId, 2));

        var resource = RepositoryMapping.ToRanking(page, limit: 2, cursor: null, Paths);

        Assert.Equal("week", resource.Period);
        Assert.Equal("/v1/rankings/week?limit=2", resource.Links.Self.Href);
        Assert.Equal("/v1/repositories/{owner}/{name}", resource.Links.Repository.Href);
        Assert.True(resource.Links.Repository.Templated);
        var next = Assert.IsType<Link>(resource.Links.Next);
        var cursor = Uri.UnescapeDataString(next.Href.Split("cursor=")[1].Split('&')[0]);
        Assert.True(RepositoryCursors.TryDecodeRanking(cursor, out var position));
        Assert.Equal(new RankingPosition(runId, 2), position);
        Assert.EndsWith("&limit=2", next.Href, StringComparison.Ordinal);

        Assert.Null(resource.Embedded.Entries[0].GrowthPercent);
        Assert.Equal(21.21m, resource.Embedded.Entries[1].GrowthPercent);
        Assert.Equal("b/two", resource.Embedded.Entries[1].Embedded.Repository.FullName);

        using var json = Serialize(resource);
        var root = json.RootElement;
        Assert.Equal("2026-12-15", root.GetProperty("asOf").GetString());
        Assert.Equal("2026-12-08", root.GetProperty("windowStart").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("snapshotAt").ValueKind);
        Assert.Equal("Rust", root.GetProperty("languages")[0].GetProperty("language").GetString());
        var first = root.GetProperty("_embedded").GetProperty("entries")[0];
        Assert.Equal(JsonValueKind.Null, first.GetProperty("previousRank").ValueKind);
        Assert.Equal(JsonValueKind.Null, first.GetProperty("growthPercent").ValueKind);
        Assert.Equal(90, first.GetProperty("_embedded").GetProperty("repository").GetProperty("trend").GetArrayLength());
        Assert.False(first.TryGetProperty("_links", out _));
    }

    [Fact]
    public void TheLastRankingPageHasNoNextLinkAndKeepsItsCursorInSelf()
    {
        var page = new RankingPage(
            new RankingView(RankingPeriod.Day, new DateOnly(2026, 12, 15), new DateOnly(2026, 12, 14), PublishedAt, PublishedAt, 1, 1, []),
            [],
            Next: null);
        var cursor = RepositoryCursors.EncodeRanking(new RankingPosition(Guid.CreateVersion7(), 50));

        var resource = RepositoryMapping.ToRanking(page, limit: 50, cursor, Paths);

        Assert.Null(resource.Links.Next);
        Assert.Equal($"/v1/rankings/day?cursor={cursor}&limit=50", resource.Links.Self.Href);
        using var json = Serialize(resource);
        Assert.False(json.RootElement.GetProperty("_links").TryGetProperty("next", out _));
    }

    [Fact]
    public void ARepositoryShowsNetChangeInsteadOfAStarFlowAndAtMostFourRelated()
    {
        var netChange = new int?[RecentStars.NetChangeDays];
        netChange[^1] = -3;
        netChange[^2] = 12;
        var history = new int?[GetRepository.WeeklyRankDays];
        history[^1] = 8;
        var view = new RepositoryView(
            Summary("Octo", "Spoon", Trend(2)),
            Forks: 10,
            Licence: null,
            Homepage: null,
            TrackedSince: new DateOnly(2026, 11, 1),
            Archived: false,
            SnapshotAt: null,
            UpdatedAt: PublishedAt,
            WeeklyRank: null,
            history,
            netChange,
            [Summary("x", "one", null), Summary("x", "two", null), Summary("x", "three", null), Summary("x", "four", null)]);

        var resource = RepositoryMapping.ToRepository(view, Paths);

        Assert.Equal("/v1/repositories/Octo/Spoon", resource.Links.Self.Href);
        Assert.Equal("/v1/repositories/Octo/Spoon/star-history", resource.Links.StarHistory.Href);
        Assert.Equal("/v1/rankings/{period}{?cursor,limit}", resource.Links.Rankings.Href);
        Assert.True(resource.Links.Rankings.Templated);
        Assert.Equal("https://github.com/Octo/Spoon", resource.Links.Original.Href);
        Assert.Equal(4, resource.Embedded.Related.Count);

        using var json = Serialize(resource);
        var root = json.RootElement;
        Assert.Equal(JsonValueKind.Null, root.GetProperty("weeklyRank").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("licence").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("snapshotAt").ValueKind);
        Assert.Equal(30, root.GetProperty("dailyNetChange").GetArrayLength());
        Assert.Equal(-3, root.GetProperty("dailyNetChange")[29].GetInt32());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("dailyNetChange")[0].ValueKind);
        Assert.Equal(30, root.GetProperty("weeklyRankHistory").GetArrayLength());
        Assert.Equal(8, root.GetProperty("weeklyRankHistory")[29].GetInt32());
        foreach (var unmeasurable in new[] { "unstars", "flow", "added", "removed", "news" })
        {
            Assert.False(root.TryGetProperty(unmeasurable, out _));
        }

        Assert.Equal(4, root.GetProperty("_embedded").GetProperty("related").GetArrayLength());
    }

    [Fact]
    public void AStarHistoryLinksToTheOlderWindowOnlyWhenOneExists()
    {
        var older = new StarHistoryView(
            "octo", "spoon", new DateOnly(2025, 12, 15), new DateOnly(2026, 12, 15),
            [new StarPoint(new DateOnly(2026, 12, 14), 10), new StarPoint(new DateOnly(2026, 12, 15), 12)],
            new DateOnly(2025, 1, 1),
            new DateOnly(2025, 12, 14));

        var resource = RepositoryMapping.ToStarHistory(older, cursor: null, Paths);

        Assert.Equal("/v1/repositories/octo/spoon/star-history", resource.Links.Self.Href);
        var previous = Assert.IsType<Link>(resource.Links.Previous);
        var cursor = previous.Href.Split("cursor=")[1];
        Assert.True(RepositoryCursors.TryDecodeStarHistory(Uri.UnescapeDataString(cursor), out var end));
        Assert.Equal(new DateOnly(2025, 12, 14), end);
        Assert.Equal([10, 12], resource.Points.Select(point => point.Stars));

        var first = RepositoryMapping.ToStarHistory(older with { PreviousWindowEnd = null }, cursor, Paths);
        Assert.Null(first.Links.Previous);
        Assert.Equal($"/v1/repositories/octo/spoon/star-history?cursor={cursor}", first.Links.Self.Href);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-cursor")]
    [InlineData("UgAAAAAAAAAAAAAAAAAAAAAAAAE")]
    public void MalformedRankingCursorsAreRejected(string cursor)
    {
        Assert.False(RepositoryCursors.TryDecodeRanking(cursor, out _));
    }

    [Fact]
    public void CursorsOfOneKindAreNotReadAsTheOther()
    {
        var ranking = RepositoryCursors.EncodeRanking(new RankingPosition(Guid.CreateVersion7(), 50));
        var history = RepositoryCursors.EncodeStarHistory(new DateOnly(2026, 1, 1));

        Assert.False(RepositoryCursors.TryDecodeStarHistory(ranking, out _));
        Assert.False(RepositoryCursors.TryDecodeRanking(history, out _));
        Assert.True(ranking.Length <= RepositoryCursors.MaxLength);
    }

    private static RepositorySummaryView Summary(string owner, string name, IReadOnlyList<int?>? trend) =>
        new(
            owner,
            name,
            Description: null,
            Language: null,
            Topics: [],
            Stars: 42,
            trend is null ? StarGains.None : new StarGains(1, null, null),
            trend,
            trend is null ? null : new DateOnly(2026, 12, 15));

    private static int?[] Trend(int seed) =>
        [.. Enumerable.Range(0, RecentStars.TrendDays).Select(day => day < 10 ? (int?)null : seed + day)];

    private static JsonDocument Serialize<T>(T resource) =>
        JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(resource, HalJson));
}
