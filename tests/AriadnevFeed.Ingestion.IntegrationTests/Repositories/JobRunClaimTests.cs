using AriadnevFeed.Application.Repositories;
using AriadnevFeed.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AriadnevFeed.Ingestion.IntegrationTests.Repositories;

public sealed class JobRunClaimTests(PlatformContainers platform) : IClassFixture<PlatformContainers>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OfTwoHostsClaimingTheSameRunExactlyOneGetsIt()
    {
        await using var first = await CollectionHarness.CreateAsync(platform);
        await using var second = await CollectionHarness.CreateAsync(platform, empty: false);
        var stores = new[] { first, second }.Select(host => host.Services.GetRequiredService<IJobRunStore>()).ToArray();
        var now = first.Clock.GetUtcNow();

        for (var round = 0; round < 10; round++)
        {
            var key = $"round-{round}";
            var claims = await Task.WhenAll(stores.Select(store => store.TryClaimAsync("job", key, now, Token)));
            Assert.Single(claims, claim => claim is not null);
        }
    }

    [Fact]
    public async Task TwoHostsRunningTogetherRunEachJobOnce()
    {
        await using var first = await CollectionHarness.CreateAsync(platform);
        await using var second = await CollectionHarness.CreateAsync(platform, empty: false);

        await Task.WhenAll(first.RunAsync(), second.RunAsync());
        // Housekeeping and ranking wait for the sweep, so the host that skipped the sweep may not have reached them.
        await first.RunAsync();

        Assert.Equal("5", await first.ScalarAsync("SELECT count(*) FROM repositories.job_runs"));
        // One host did the searching and one the sweep: two search queries, one GraphQL batch.
        Assert.Equal(3, first.StandIn.State.ApiRequests.Count + second.StandIn.State.ApiRequests.Count);
    }

    [Fact]
    public async Task ADoneRunStaysDoneAFailedOneWaitsAndASilentOneIsTakenOver()
    {
        await using var harness = await CollectionHarness.CreateAsync(platform);
        var jobs = harness.Services.GetRequiredService<IJobRunStore>();
        var start = harness.Clock.GetUtcNow();

        var done = await jobs.TryClaimAsync("done", "key", start, Token);
        await jobs.FinishAsync(done!, JobOutcomes.Succeeded, null, start, Token);
        Assert.Null(await jobs.TryClaimAsync("done", "key", start.AddDays(1), Token));

        var failed = await jobs.TryClaimAsync("failed", "key", start, Token);
        await jobs.FinishAsync(failed!, JobOutcomes.Failed, "Timeout", start, Token);
        Assert.Null(await jobs.TryClaimAsync("failed", "key", start.AddMinutes(14), Token));
        Assert.NotNull(await jobs.TryClaimAsync("failed", "key", start.AddMinutes(15), Token));

        var stopped = await jobs.TryClaimAsync("stopped", "key", start, Token);
        await jobs.FinishAsync(stopped!, JobOutcomes.Interrupted, null, start, Token);
        Assert.False(await jobs.IsFinishedAsync("stopped", "key", Token));
        Assert.NotNull(await jobs.TryClaimAsync("stopped", "key", start, Token));

        var silent = await jobs.TryClaimAsync("silent", "key", start, Token);
        Assert.True(await jobs.HeartbeatAsync(silent!, start.AddHours(1), Token));
        Assert.Null(await jobs.TryClaimAsync("silent", "key", start.AddHours(3), Token));
        var taken = await jobs.TryClaimAsync("silent", "key", start.AddHours(3).AddSeconds(1), Token);
        Assert.NotNull(taken);
        // The former owner can no longer report on it.
        Assert.False(await jobs.HeartbeatAsync(silent!, start.AddHours(4), Token));
        Assert.True(await jobs.HeartbeatAsync(taken, start.AddHours(4), Token));
    }
}
