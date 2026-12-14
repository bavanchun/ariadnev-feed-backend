#if DEBUG
using AriadnevFeed.Tests.GitHubStandIn;
using AriadnevFeed.Tests.Support;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace AriadnevFeed.Ingestion.IntegrationTests.Repositories;

public sealed class DevelopmentSeederTests(PlatformContainers platform) : IClassFixture<PlatformContainers>
{
    private const string NextDayPath = "/development/repositories/next-day";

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

    [Fact]
    public async Task TheNextDayRequestAddsADayOfCountsAndPublishesItsRankings()
    {
        var token = TestContext.Current.CancellationToken;
        await using var harness = await CollectionHarness.CreateAsync(
            platform, args: ["--Repositories:SeedDevelopmentData=true", "--HealthPort=18999"]);
        var seeder = Assert.Single(
            harness.Services.GetServices<IHostedService>(),
            service => string.Equals(service.GetType().Name, "DevelopmentRepositorySeeder", StringComparison.Ordinal));
        await seeder.StartAsync(token);
        await harness.RunAsync();
        var route = Assert.Single(
            harness.Routes, endpoint => string.Equals(endpoint.RoutePattern.RawText, NextDayPath, StringComparison.Ordinal));

        await using var scope = harness.Services.CreateAsyncScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.Request.Method = HttpMethods.Post;
        context.Response.Body = new MemoryStream();
        await route.RequestDelegate!(context);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        var tomorrow = harness.Today.AddDays(1);
        Assert.Equal(
            ["day,week,month", "day,week,month"],
            await harness.ReadAsync(
                "SELECT array_to_string(periods, ',') FROM repositories.ranking_publications ORDER BY as_of"));
        Assert.Equal(
            "42",
            await harness.ScalarAsync(
                "SELECT DISTINCT count(*) FROM repositories.star_snapshots GROUP BY repository_id"));
        Assert.NotEqual(
            "0",
            await harness.ScalarAsync(FormattableString.Invariant(
                $"""
                 SELECT count(e.previous_rank) FROM repositories.ranking_entries e
                 JOIN repositories.ranking_runs n ON n.id = e.run_id
                 WHERE n.as_of = '{tomorrow:yyyy-MM-dd}'
                 """)),
            StringComparer.Ordinal);
    }
}
#endif
