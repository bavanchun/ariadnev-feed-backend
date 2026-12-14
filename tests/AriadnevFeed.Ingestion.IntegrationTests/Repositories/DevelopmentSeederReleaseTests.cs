#if !DEBUG
using AriadnevFeed.Tests.Support;
using Xunit;

namespace AriadnevFeed.Ingestion.IntegrationTests.Repositories;

/// <summary>What a Release build leaves out. Run with <c>-c Release</c>.</summary>
public sealed class DevelopmentSeederReleaseTests(PlatformContainers platform) : IClassFixture<PlatformContainers>
{
    [Fact]
    public async Task NeitherTheSeederNorItsNextDayRouteExists()
    {
        await using var harness = await CollectionHarness.CreateAsync(
            platform, args: ["--Repositories:SeedDevelopmentData=true", "--HealthPort=18999"]);

        Assert.Null(typeof(IngestionHost).Assembly.GetType("AriadnevFeed.Ingestion.DevelopmentRepositorySeeder"));
        Assert.DoesNotContain(
            harness.Routes,
            endpoint => endpoint.RoutePattern.RawText?.Contains("development", StringComparison.Ordinal) == true);
    }
}
#endif
