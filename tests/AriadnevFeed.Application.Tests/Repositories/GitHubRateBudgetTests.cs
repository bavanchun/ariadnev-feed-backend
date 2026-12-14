using AriadnevFeed.Infrastructure.Repositories;
using Xunit;

namespace AriadnevFeed.Application.Tests.Repositories;

public sealed class GitHubRateBudgetTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);

    private readonly ManualClock _clock = new(Now);

    [Fact]
    public void NothingKnownMeansNoWait()
    {
        var budget = new GitHubRateBudget(_clock, 500);

        Assert.Equal(TimeSpan.Zero, budget.DelayBeforeQuery());
        Assert.Equal(TimeSpan.Zero, budget.DelayBeforeSearch());
    }

    [Theory]
    [InlineData(1, 501, false)]
    [InlineData(1, 500, true)]
    [InlineData(3, 503, false)]
    [InlineData(3, 502, true)]
    public void QueriesStopWhenTheNextOneWouldLeaveLessThanTheReserve(int cost, int remaining, bool waits)
    {
        var budget = new GitHubRateBudget(_clock, 500);

        budget.RecordPoints(cost, remaining, Now.AddMinutes(20));

        Assert.Equal(waits ? TimeSpan.FromMinutes(20) : TimeSpan.Zero, budget.DelayBeforeQuery());
    }

    [Fact]
    public void QueriesResumeOnceTheWindowResets()
    {
        var budget = new GitHubRateBudget(_clock, 500);
        budget.RecordPoints(1, 10, Now.AddMinutes(20));

        _clock.Advance(TimeSpan.FromMinutes(19));
        Assert.Equal(TimeSpan.FromMinutes(1), budget.DelayBeforeQuery());

        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(TimeSpan.Zero, budget.DelayBeforeQuery());
    }

    [Fact]
    public void SearchesAreCountedApartFromQueryPoints()
    {
        var budget = new GitHubRateBudget(_clock, 500);

        budget.RecordSearches(0, Now.AddSeconds(30));

        Assert.Equal(TimeSpan.FromSeconds(30), budget.DelayBeforeSearch());
        Assert.Equal(TimeSpan.Zero, budget.DelayBeforeQuery());

        budget.RecordSearches(1, Now.AddSeconds(30));

        Assert.Equal(TimeSpan.Zero, budget.DelayBeforeSearch());
    }

    [Fact]
    public void ASecondaryLimitHoldsBackBothAndTheLongerWaitStands()
    {
        var budget = new GitHubRateBudget(_clock, 500);

        budget.BlockFor(TimeSpan.FromSeconds(90));
        budget.BlockFor(TimeSpan.FromSeconds(30));

        Assert.Equal(TimeSpan.FromSeconds(90), budget.DelayBeforeQuery());
        Assert.Equal(TimeSpan.FromSeconds(90), budget.DelayBeforeSearch());
    }

    [Theory]
    [InlineData(1, 60)]
    [InlineData(2, 120)]
    [InlineData(4, 480)]
    public void AnUnexplainedLimitBacksOffExponentiallyFromOneMinute(int attempt, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), GitHubRateBudget.Backoff(attempt));

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan time) => _now += time;
    }
}
