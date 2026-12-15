using System.Text.Json;
using AriadnevFeed.Api.Repositories.Live;
using AriadnevFeed.Application.Repositories.Queries;
using AriadnevFeed.Domain.Repositories;
using Xunit;

namespace AriadnevFeed.Api.ContractTests;

public sealed class RankingEventFormatTests
{
    private static readonly DateOnly Day = new(2026, 12, 15);

    [Fact]
    public void AnEventCarriesItsDateAsIdTheEventNameAndOneLineOfJson()
    {
        var publication = new RankingPublicationRow(
            Day,
            [RankingPeriod.Day, RankingPeriod.Week, RankingPeriod.Month],
            new DateTimeOffset(2026, 12, 15, 9, 30, 0, TimeSpan.FromHours(7)));

        var frame = RankingEventFormat.Event(publication);

        Assert.EndsWith("\n\n", frame, StringComparison.Ordinal);
        var lines = frame[..^2].Split('\n');
        Assert.Equal(3, lines.Length);
        Assert.Equal("id: 2026-12-15", lines[0]);
        Assert.Equal("event: rankings-published", lines[1]);
        Assert.StartsWith("data: ", lines[2], StringComparison.Ordinal);

        using var data = JsonDocument.Parse(lines[2]["data: ".Length..]);
        var root = data.RootElement;
        Assert.Equal(["asOf", "periods", "publishedAt"], root.EnumerateObject().Select(static property => property.Name).ToArray());
        Assert.Equal("2026-12-15", root.GetProperty("asOf").GetString());
        Assert.Equal(["day", "week", "month"], root.GetProperty("periods").EnumerateArray().Select(static period => period.GetString()).ToArray());
        Assert.Equal("2026-12-15T02:30:00+00:00", root.GetProperty("publishedAt").GetString());
    }

    [Fact]
    public void TheStreamOpensWithTheRetryHintAndKeepsAliveWithAComment()
    {
        Assert.Equal("retry: 10000\n\n", RankingEventFormat.Opening(null));
        Assert.Equal(": keep-alive\n\n", RankingEventFormat.Heartbeat);
    }

    [Fact]
    public void TheOpeningFrameCanCarryTheNewestIdWithoutAnyData()
    {
        Assert.Equal("retry: 10000\nid: 2026-12-15\n\n", RankingEventFormat.Opening(Day));
    }

    [Theory]
    [InlineData(0d, 900d)]
    [InlineData(0.5, 855d)]
    [InlineData(0.999999, 810.0001)]
    public void AStreamLifetimeIsShortenedByAtMostATenth(double sample, double expectedSeconds)
    {
        var lifetime = RankingEventFormat.Lifetime(TimeSpan.FromMinutes(15), sample, TimeSpan.FromSeconds(20));

        Assert.Equal(expectedSeconds, lifetime.TotalSeconds, precision: 3);
        Assert.InRange(lifetime, TimeSpan.FromMinutes(13.5), TimeSpan.FromMinutes(15));
    }

    [Theory]
    [InlineData(0d, 1000)]
    [InlineData(0.999999, 960)]
    public void AJitteredLifetimeNeverFallsBelowOneHeartbeat(double sample, int expectedMilliseconds)
    {
        var lifetime = RankingEventFormat.Lifetime(TimeSpan.FromSeconds(1), sample, TimeSpan.FromMilliseconds(960));

        Assert.Equal(expectedMilliseconds, lifetime.TotalMilliseconds, precision: 0);
    }

    [Fact]
    public void AHeartbeatLongerThanTheLifetimeLeavesTheLifetimeUnjittered()
    {
        Assert.Equal(
            TimeSpan.FromSeconds(1),
            RankingEventFormat.Lifetime(TimeSpan.FromSeconds(1), 0.5, TimeSpan.FromSeconds(5)));
    }

    [Theory]
    [InlineData(-0.1)]
    [InlineData(1d)]
    public void ALifetimeSampleOutsideTheUnitIntervalIsRefused(double sample)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => RankingEventFormat.Lifetime(TimeSpan.FromMinutes(15), sample, TimeSpan.FromSeconds(20)));
    }

    [Theory]
    [InlineData("2026-12-15", true)]
    [InlineData("2024-02-29", true)]
    [InlineData("2026-02-30", false)]
    [InlineData("2026-12-15T00:00:00Z", false)]
    [InlineData(" 2026-12-15", false)]
    [InlineData("15/12/2026", false)]
    [InlineData("20261215", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyADateWrittenAsTheStreamWritesItIsALastEventId(string? value, bool valid)
    {
        Assert.Equal(valid, RankingEventFormat.TryParseLastEventId(value, out var asOf));
        if (valid)
        {
            Assert.Equal(value, RankingEventFormat.EventId(asOf));
        }
    }

    [Fact]
    public void ReplayReturnsExactlyThePublicationsAfterTheLastSeenOldestFirst()
    {
        var latest = Publications(7);

        var replay = RankingEventFormat.Replay(latest, Day.AddDays(-3));

        Assert.Equal([Day.AddDays(-2), Day.AddDays(-1), Day], replay.Select(static publication => publication.AsOf));
    }

    [Fact]
    public void ReplayIsBoundedToTheSevenNewestPublications()
    {
        var replay = RankingEventFormat.Replay(Publications(10), Day.AddDays(-30));

        Assert.Equal(GetLatestPublications.MaxTake, replay.Count);
        Assert.Equal(Enumerable.Range(0, 7).Select(static offset => Day.AddDays(offset - 6)), replay.Select(static publication => publication.AsOf));
    }

    [Fact]
    public void NothingIsReplayedWithoutALastSeenIdOrWhenTheClientIsCurrent()
    {
        Assert.Empty(RankingEventFormat.Replay(Publications(7), null));
        Assert.Empty(RankingEventFormat.Replay(Publications(7), Day));
        Assert.Empty(RankingEventFormat.Replay(Publications(7), Day.AddDays(3)));
        Assert.Empty(RankingEventFormat.Replay([], Day.AddDays(-1)));
    }

    // Newest first, as the database returns them.
    private static RankingPublicationRow[] Publications(int count) =>
    [
        .. Enumerable.Range(0, count).Select(static daysAgo => new RankingPublicationRow(
            Day.AddDays(-daysAgo),
            [RankingPeriod.Day],
            new DateTimeOffset(Day.AddDays(-daysAgo).ToDateTime(new TimeOnly(3, 0)), TimeSpan.Zero))),
    ];
}
