#if DEBUG
using AriadnevFeed.Tests.GitHubStandIn;
using AriadnevFeed.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace AriadnevFeed.Ingestion.IntegrationTests.Repositories;

public sealed class DevelopmentSeederTests(PlatformContainers platform) : IClassFixture<PlatformContainers>
{
    [Fact]
    public async Task TheSeedGivesFortyDaysOfHistoryThatTodaysSweepContinues()
    {
        var token = TestContext.Current.CancellationToken;
        await using var harness = await CollectionHarness.CreateAsync(
            platform, args: ["--Repositories:SeedDevelopmentData=true"]);
        var seeder = Assert.Single(
            harness.Services.GetServices<IHostedService>(),
            service => string.Equals(service.GetType().Name, "DevelopmentRepositorySeeder", StringComparison.Ordinal));

        await seeder.StartAsync(token);
        await seeder.StartAsync(token);
        await harness.RunAsync();

        var seeded = RepositoryFixtures.All.Count(repository => !repository.Fork && !repository.Archived);
        Assert.Equal(
            [FormattableString.Invariant($"seed {seeded}")],
            await harness.ReadAsync(
                "SELECT discovered_via || ' ' || count(*) FROM repositories.repositories GROUP BY discovered_via"));
        Assert.Equal(
            ["41"],
            await harness.ReadAsync(
                "SELECT DISTINCT count(*) FROM repositories.star_snapshots GROUP BY repository_id"));
        Assert.Equal(
            "0",
            await harness.ScalarAsync("SELECT count(*) FROM repositories.job_runs WHERE outcome <> 'succeeded'"));
    }
}
#endif
