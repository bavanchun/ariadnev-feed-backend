using AriadnevFeed.Application.Repositories.Queries;
using Xunit;

namespace AriadnevFeed.Application.Tests.Repositories;

public sealed class RecentStarsTests
{
    private static readonly Guid Id = Guid.CreateVersion7();
    private static readonly DateOnly End = new(2026, 3, 2);
    private static readonly DateTimeOffset LongAgo = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void BeforeTheFirstCountEveryFigureIsUnknown()
    {
        var recent = RecentStars.From(null, LongAgo, []);

        Assert.Null(recent.Trend());
        Assert.Null(recent.EndsOn);
        Assert.Null(recent.LatestCapturedAt);
        Assert.Equal(StarGains.None, recent.Gains());
    }

    [Fact]
    public void AFullHistoryGivesEveryGainTheTrendAndTheDailyNetChange()
    {
        var recent = RecentStars.From(End, LongAgo, Counts(daysBack: 120, stars: day => 1000 + (3 * day)));

        var trend = recent.Trend()!;
        Assert.Equal(RecentStars.TrendDays, trend.Count);
        Assert.Equal(1000 + (3 * 120), trend[^1]);
        Assert.Equal(1000 + (3 * 31), trend[0]);
        Assert.Equal(new StarGains(3, 21, 90), recent.Gains());
        var netChange = recent.DailyNetChange(End);
        Assert.Equal(RecentStars.NetChangeDays, netChange.Count);
        Assert.All(netChange, day => Assert.Equal(3, day));
    }

    [Fact]
    public void AShortHistoryLeavesTheOlderFiguresNullAndInventsNothing()
    {
        var recent = RecentStars.From(End, LongAgo, Counts(daysBack: 3, stars: day => 50 + day));

        var trend = recent.Trend()!;
        Assert.Equal(86, trend.Count(point => point is null));
        Assert.Equal(new int?[] { 50, 51, 52, 53 }, trend.TakeLast(4));
        Assert.Equal(new StarGains(1, null, null), recent.Gains());
        var netChange = recent.DailyNetChange(End);
        Assert.Equal(new int?[] { 1, 1, 1 }, netChange.TakeLast(3));
        Assert.All(netChange.Take(27), day => Assert.Null(day));
    }

    [Fact]
    public void ARepositoryCreatedInsideAWindowStartsItFromZero()
    {
        var createdAt = new DateTimeOffset(End.AddDays(-2).ToDateTime(new TimeOnly(9, 0)), TimeSpan.Zero);
        var recent = RecentStars.From(End, createdAt, Counts(daysBack: 1, stars: day => 40 * day));

        Assert.Equal(new StarGains(40, 40, 40), recent.Gains());
        Assert.Equal(new int?[] { 0, 40 }, recent.DailyNetChange(End).TakeLast(2));
    }

    [Fact]
    public void CountsOutsideTheWindowAreIgnoredAndTheLatestCaptureIsReported()
    {
        var captured = new DateTimeOffset(2026, 3, 2, 1, 15, 0, TimeSpan.Zero);
        DailyStars[] counts =
        [
            new(Id, End.AddDays(1), 999, captured),
            new(Id, End.AddDays(-RecentStars.TrendDays), 999, captured),
            new(Id, End, 10, captured),
        ];

        var recent = RecentStars.From(End, LongAgo, counts);

        Assert.Equal(captured, recent.LatestCapturedAt);
        Assert.Equal(1, recent.Trend()!.Count(point => point is not null));
    }

    [Fact]
    public void WeeklyPlacesEndOnTheLatestPublicationAndLeaveGapsEmpty()
    {
        WeeklyPlace[] places =
        [
            new(End, 4, 6, 900),
            new(End.AddDays(-1), 6, null, 880),
            new(End.AddDays(-2), null, null, 870),
            new(End.AddDays(-40), 1, 1, 100),
        ];

        Assert.Equal(new WeeklyRankView(4, 6, 900), WeeklyPlaces.Current(places));
        var history = WeeklyPlaces.History(places, 30);
        Assert.Equal(30, history.Count);
        Assert.Equal(new int?[] { null, 6, 4 }, history.TakeLast(3));
        Assert.Equal(28, history.Count(place => place is null));
    }

    [Fact]
    public void WithoutAPlaceInTheLatestWeekRankingThereIsNoCurrentPlace()
    {
        Assert.Null(WeeklyPlaces.Current([new WeeklyPlace(End, null, null, 900), new WeeklyPlace(End.AddDays(-1), 3, 2, 890)]));
        Assert.Null(WeeklyPlaces.Current([]));
        Assert.All(WeeklyPlaces.History([], 30), place => Assert.Null(place));
    }

    /// <summary>Daily counts from <paramref name="daysBack"/> days before the end through the end.</summary>
    private static DailyStars[] Counts(int daysBack, Func<int, int> stars) =>
        [.. Enumerable.Range(0, daysBack + 1).Select(day => new DailyStars(
            Id,
            End.AddDays(day - daysBack),
            stars(day),
            new DateTimeOffset(End.AddDays(day - daysBack).ToDateTime(new TimeOnly(1, 0)), TimeSpan.Zero)))];
}
