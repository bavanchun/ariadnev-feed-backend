using AriadnevFeed.Application.Repositories;
using Xunit;

namespace AriadnevFeed.Application.Tests.Repositories;

public sealed class EvictionRuleTests
{
    private static readonly DateOnly Today = new(2026, 6, 30);

    [Theory]
    [InlineData(60, 9, false, true)]
    [InlineData(59, 9, false, false)]
    [InlineData(60, 10, false, false)]
    [InlineData(60, -5, false, true)]
    [InlineData(60, 0, true, false)]
    [InlineData(60, null, false, false)]
    public void ARepositoryPausesAfterSixtyDaysWithLittleGainAndNoRankedPlace(
        int trackedDays, int? gain, bool ranked, bool expected)
    {
        var standing = Standing(1, trackedDays, gain, ranked);

        Assert.Equal(expected, new EvictionRule().ShouldPause(standing, Today));
    }

    [Theory]
    [InlineData(109, false)]
    [InlineData(110, true)]
    [InlineData(95, false)]
    public void APausedRepositoryResumesOnceItHasGainedTenStars(int starsNow, bool expected) =>
        Assert.Equal(expected, new EvictionRule().ShouldResume(100, starsNow));

    [Fact]
    public void TheSlowestGrowingUnrankedRepositoriesGiveUpTheirPlace()
    {
        RepositoryStanding[] standings =
        [
            Standing(1, 90, 500, false),
            Standing(2, 90, -3, true),
            Standing(3, 29, -100, false),
            Standing(4, 30, 4, false),
            Standing(5, 90, null, false),
            Standing(6, 45, 2, false),
        ];

        var displaced = new EvictionRule().SelectToDisplace(standings, 2, Today);

        Assert.Equal([standings[5].Id, standings[3].Id], displaced);
    }

    private static RepositoryStanding Standing(int id, int trackedDays, int? gain, bool ranked) => new()
    {
        Id = new Guid(id, 0, 0, new byte[8]),
        FirstTrackedOn = Today.AddDays(-trackedDays),
        Gain = gain,
        Ranked = ranked,
    };
}
