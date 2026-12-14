using AriadnevFeed.Domain.Repositories;
using Xunit;

namespace AriadnevFeed.Domain.Tests.Repositories;

public sealed class RankingRulesTests
{
    [Fact]
    public void GainOrdersFirstThenGrowthPercentageThenName()
    {
        var ordered = RankingRules.Order(
        [
            new RankingFigures("o/zulu", 88, 90),
            new RankingFigures("o/slower", 1000, 1020),
            new RankingFigures("o/charlie", 200, 220),
            new RankingFigures("o/biggest", 5000, 5100),
            new RankingFigures("o/bravo", 200, 220),
            new RankingFigures("o/small", 30, 50),
            new RankingFigures("o/zulua", 88, 90),
            new RankingFigures("o/zulu-b", 88, 90),
        ]);

        // A tie without a percentage comes after one with it, and names compare byte by byte.
        Assert.Equal(
            ["o/biggest", "o/bravo", "o/charlie", "o/slower", "o/small", "o/zulu", "o/zulu-b", "o/zulua"],
            ordered.Select(entry => entry.FullNameKey),
            StringComparer.Ordinal);
    }

    [Theory]
    [InlineData(99, 199, null)]
    [InlineData(100, 200, "1")]
    [InlineData(400, 500, "0.25")]
    [InlineData(0, 70, null)]
    public void TheGrowthPercentageNeedsOneHundredStarsAtTheStart(int start, int end, string? expected) => Assert.Equal(
        expected is null ? null : decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture),
        new RankingFigures("o/a", start, end).GrowthRatio);

    [Theory]
    [InlineData(10, 11, true)]
    [InlineData(10, 10, false)]
    [InlineData(10, 9, false)]
    [InlineData(null, 11, false)]
    public void ARepositoryRanksOnlyWithAKnownStartAndAGain(int? start, int end, bool ranks) =>
        Assert.Equal(ranks, RankingRules.Measure("o/a", start, end) is not null);

    [Fact]
    public void AMissingBaselineCountsAsZeroOnlyForARepositoryCreatedInsideTheWindow()
    {
        var baseline = new DateOnly(2027, 1, 4);
        var windowStart = new DateTimeOffset(2027, 1, 4, 0, 0, 0, TimeSpan.Zero);

        Assert.Equal(0, RankingRules.StartingStars(null, windowStart, baseline));
        Assert.Null(RankingRules.StartingStars(null, windowStart.AddTicks(-1), baseline));
        // 06:59 in Asia/Saigon is still the day before in UTC.
        Assert.Null(RankingRules.StartingStars(
            null, new DateTimeOffset(2027, 1, 4, 6, 59, 0, TimeSpan.FromHours(7)), baseline));
        Assert.Equal(12, RankingRules.StartingStars(12, windowStart, baseline));
    }

    [Theory]
    [InlineData("2027-01-01", RankingPeriod.Day, "2026-12-31")]
    [InlineData("2027-01-03", RankingPeriod.Week, "2026-12-27")]
    [InlineData("2027-03-01", RankingPeriod.Month, "2027-01-30")]
    [InlineData("2028-03-01", RankingPeriod.Month, "2028-01-31")]
    public void TheBaselineIsTheWindowLengthBeforeTheDay(string asOf, RankingPeriod period, string expected) =>
        Assert.Equal(Day(expected), RankingRules.BaselineDate(Day(asOf), period));

    [Fact]
    public void ADayIsOverdueFromSixOClockUtc()
    {
        var day = new DateOnly(2027, 1, 1);
        var six = new DateTimeOffset(2027, 1, 1, 6, 0, 0, TimeSpan.Zero);

        Assert.False(RankingRules.IsOverdue(day, six.AddTicks(-1)));
        Assert.True(RankingRules.IsOverdue(day, six));
        Assert.True(RankingRules.IsOverdue(day, six.ToOffset(TimeSpan.FromHours(7))));
    }

    [Theory]
    [InlineData(RepositoryState.Active, true)]
    [InlineData(RepositoryState.Paused, true)]
    [InlineData(RepositoryState.Excluded, false)]
    [InlineData(RepositoryState.Gone, false)]
    public void OnlyActiveAndPausedRepositoriesRank(RepositoryState state, bool ranks) =>
        Assert.Equal(ranks, RankingRules.CanRank(state));

    private static DateOnly Day(string value) =>
        DateOnly.ParseExact(value, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
}
