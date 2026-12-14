using System.Globalization;
using AriadnevFeed.Tests.GitHubStandIn;
using AriadnevFeed.Tests.Support;
using Xunit;

namespace AriadnevFeed.Ingestion.IntegrationTests.Repositories;

public sealed class SnapshotSweepIntegrationTests(PlatformContainers platform) : IClassFixture<PlatformContainers>
{
    private const string Sweep = "snapshot-sweep";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task EveryActiveRepositoryGetsOneCountADayAndARerunAddsNone()
    {
        await using var harness = await CollectionHarness.CreateAsync(platform);
        var expected = RepositoryFixtures.All.Count(repository => !repository.Fork && !repository.Archived);

        await harness.RunAsync();

        Assert.Equal(
            ["discover-search", "ensure-partitions", "housekeeping", "rank", "snapshot-sweep"],
            await harness.ReadAsync("SELECT job FROM repositories.job_runs WHERE outcome = 'succeeded' ORDER BY job"));
        Assert.Equal(Text(expected), await harness.ScalarAsync("SELECT count(*) FROM repositories.star_snapshots"));
        Assert.Equal(
            Text(expected),
            await harness.ScalarAsync(FormattableString.Invariant(
                $"SELECT count(*) FROM repositories.repositories WHERE last_snapshot_on = '{harness.Today:yyyy-MM-dd}'")));
        var total = await harness.ScalarAsync("SELECT sum(stars) FROM repositories.star_snapshots");

        // A second run of the same day, with the claims and the progress lost and the counts moved on.
        await harness.ExecuteAsync("DELETE FROM repositories.job_runs");
        await harness.ExecuteAsync("UPDATE repositories.repositories SET last_snapshot_on = NULL");
        harness.StandIn.State.Repositories =
            [.. RepositoryFixtures.All.Select(repository => repository with { Stars = repository.Stars + 7 })];
        await harness.RunAsync();

        Assert.Equal("succeeded", await harness.JobAsync(Sweep));
        Assert.Equal(Text(expected), await harness.ScalarAsync("SELECT count(*) FROM repositories.star_snapshots"));
        Assert.Equal(total, await harness.ScalarAsync("SELECT sum(stars) FROM repositories.star_snapshots"));
    }

    [Fact]
    public async Task ASweepCutShortByACrashIsTakenOverAndCompleted()
    {
        await using var harness = await CollectionHarness.CreateAsync(
            platform, repositories: [.. Enumerable.Range(1, 250).Select(number => CollectionHarness.Repository(number))]);
        using var crash = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var queries = 0;
        harness.StandIn.State.GraphQlRequested = () =>
        {
            if (Interlocked.Increment(ref queries) == 2)
            {
                crash.Cancel();
                Thread.Sleep(TimeSpan.FromMilliseconds(500));
            }
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => harness.RunAsync(crash.Token));
        harness.StandIn.State.GraphQlRequested = null;
        Assert.Equal("100", await harness.ScalarAsync("SELECT count(*) FROM repositories.star_snapshots"));
        var firstBatch = await harness.ReadAsync(
            "SELECT repository_id || ' ' || captured_at FROM repositories.star_snapshots ORDER BY 1");

        // A killed host leaves its claim open, with the last heartbeat it sent.
        await harness.ExecuteAsync(
            "UPDATE repositories.job_runs SET finished_at = NULL, outcome = NULL WHERE job = 'snapshot-sweep'");
        harness.Clock.Advance(TimeSpan.FromHours(1));
        await harness.RunAsync();
        Assert.Equal("100", await harness.ScalarAsync("SELECT count(*) FROM repositories.star_snapshots"));

        harness.Clock.Advance(TimeSpan.FromHours(1) + TimeSpan.FromMinutes(1));
        await harness.RunAsync();

        Assert.Equal("succeeded", await harness.JobAsync(Sweep));
        Assert.Equal("250", await harness.ScalarAsync("SELECT count(*) FROM repositories.star_snapshots"));
        Assert.Subset(
            (await harness.ReadAsync("SELECT repository_id || ' ' || captured_at FROM repositories.star_snapshots"))
                .ToHashSet(StringComparer.Ordinal),
            firstBatch.ToHashSet(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ARenamedRepositoryIsFollowedAndKeepsItsFormerName()
    {
        var original = CollectionHarness.Repository(1);
        await using var harness = await CollectionHarness.CreateAsync(platform, repositories: [original]);
        await harness.RunAsync();

        harness.StandIn.State.Repositories = [original with { Name = "Renamed-Project" }];
        harness.Clock.Advance(TimeSpan.FromDays(1));
        await harness.RunAsync();

        Assert.Equal(
            "Renamed-Project test-owner/renamed-project active",
            await harness.ScalarAsync("SELECT name || ' ' || full_name_key || ' ' || state FROM repositories.repositories"));
        Assert.Equal(
            "test-owner/project-1",
            await harness.ScalarAsync("SELECT full_name_key FROM repositories.repository_aliases"));
        Assert.Equal("2", await harness.ScalarAsync("SELECT count(*) FROM repositories.star_snapshots"));
    }

    [Fact]
    public async Task ARepositoryThatTookAnothersNameOwnsItFromThenOn()
    {
        var first = CollectionHarness.Repository(1, stars: 2000);
        var second = CollectionHarness.Repository(2);
        await using var harness = await CollectionHarness.CreateAsync(platform, repositories: [first, second]);
        await harness.RunAsync();

        // The two swap names, the hardest case for a unique name.
        harness.StandIn.State.Repositories = [first with { Name = second.Name }, second with { Name = first.Name }];
        harness.Clock.Advance(TimeSpan.FromDays(1));
        await harness.RunAsync();

        Assert.Equal("succeeded", await harness.JobAsync(Sweep));
        Assert.Equal(
            ["R_test_1 test-owner/project-2", "R_test_2 test-owner/project-1"],
            await harness.ReadAsync("SELECT github_node_id || ' ' || full_name_key FROM repositories.repositories ORDER BY 1"));
    }

    [Fact]
    public async Task ARepositoryGitHubNoLongerFindsIsGoneUntilItAnswersAgain()
    {
        var repository = CollectionHarness.Repository(1);
        await using var harness = await CollectionHarness.CreateAsync(platform, repositories: [repository]);
        await harness.RunAsync();

        harness.StandIn.State.Repositories = [];
        harness.Clock.Advance(TimeSpan.FromDays(1));
        await harness.RunAsync();

        Assert.Equal("gone", await harness.ScalarAsync("SELECT state FROM repositories.repositories"));
        Assert.Equal("succeeded", await harness.JobAsync(Sweep));

        harness.StandIn.State.Repositories = [repository];
        harness.Clock.Advance(TimeSpan.FromDays(1));
        await harness.RunAsync();

        Assert.Equal("active", await harness.ScalarAsync("SELECT state FROM repositories.repositories"));
        Assert.Equal("2", await harness.ScalarAsync("SELECT count(*) FROM repositories.star_snapshots"));
    }

    [Fact]
    public async Task AnyOtherErrorLeavesTheStateAloneAndTheRepositoryIsAskedAgain()
    {
        await using var harness = await CollectionHarness.CreateAsync(
            platform, repositories: [CollectionHarness.Repository(1)]);
        harness.StandIn.State.GraphQlAnswer = FormattableString.Invariant(
            $$$"""{"data":{"nodes":[null],"rateLimit":{"cost":1,"remaining":4999,"resetAt":"{{{harness.Clock.GetUtcNow().AddHours(1):O}}}"}},"errors":[{"type":"FORBIDDEN","path":["nodes",0]}]}""");

        await harness.RunAsync();

        Assert.Equal("active", await harness.ScalarAsync("SELECT state FROM repositories.repositories"));
        Assert.Equal("incomplete", await harness.JobAsync(Sweep));

        harness.StandIn.State.GraphQlAnswer = null;
        harness.Clock.Advance(TimeSpan.FromMinutes(15));
        await harness.RunAsync();

        Assert.Equal("succeeded", await harness.JobAsync(Sweep));
        Assert.Equal("1", await harness.ScalarAsync("SELECT count(*) FROM repositories.star_snapshots"));
    }

    [Fact]
    public async Task ARefusedTokenFailsTheJobsWithoutReachingTheDatabase()
    {
        await using var harness = await CollectionHarness.CreateAsync(platform);
        var token = harness.StandIn.State.ApiToken;
        harness.StandIn.State.ApiToken = "rotated-" + token;

        await harness.RunAsync();

        Assert.Equal(
            "failed GitHubReadException: Unauthorized 401",
            await harness.ScalarAsync(
                "SELECT outcome || ' ' || detail FROM repositories.job_runs WHERE job = 'discover-search'"));
        Assert.Equal(
            "0",
            await harness.ScalarAsync(
                $"SELECT count(*) FROM repositories.job_runs j WHERE strpos(j::text, '{token}') > 0"));
    }

    private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);
}
