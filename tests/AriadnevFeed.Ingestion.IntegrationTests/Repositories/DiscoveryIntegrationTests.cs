using System.Globalization;
using AriadnevFeed.Tests.Support;
using Xunit;

namespace AriadnevFeed.Ingestion.IntegrationTests.Repositories;

public sealed class DiscoveryIntegrationTests(PlatformContainers platform) : IClassFixture<PlatformContainers>
{
    [Fact]
    public async Task ForksArchivedDisabledMirroredAndExcludedRepositoriesAreNeverAdmitted()
    {
        await using var harness = await CollectionHarness.CreateAsync(
            platform,
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["Repositories:ExcludedRepositories:0"] = "Test-Owner/Project-6",
            },
            [
                CollectionHarness.Repository(1),
                CollectionHarness.Repository(2) with { Fork = true },
                CollectionHarness.Repository(3) with { Archived = true },
                CollectionHarness.Repository(4) with { Disabled = true },
                CollectionHarness.Repository(5) with { Mirror = "https://git.example.com/project.git" },
                CollectionHarness.Repository(6),
            ]);

        await harness.RunAsync();

        Assert.Equal(
            ["test-owner/project-1 search active", "test-owner/project-6 search excluded"],
            await harness.ReadAsync(
                "SELECT full_name_key || ' ' || discovered_via || ' ' || state FROM repositories.repositories ORDER BY full_name_key"));
    }

    [Fact]
    public async Task APausedRepositoryThatGrowsAgainIsCollectedAgainWithItsHistory()
    {
        const string Identity = "SELECT id::text || ' ' || first_tracked_on::text FROM repositories.repositories";
        var repository = CollectionHarness.Repository(1);
        await using var harness = await CollectionHarness.CreateAsync(platform, repositories: [repository]);
        await harness.RunAsync();
        await harness.PauseAsync("project-1");
        var before = await harness.ScalarAsync(Identity);

        harness.StandIn.State.Repositories = [repository with { Stars = 1010 }];
        harness.Clock.Advance(TimeSpan.FromDays(1));
        await harness.RunAsync();

        Assert.Equal("active", await harness.ScalarAsync("SELECT state FROM repositories.repositories"));
        Assert.Equal(before, await harness.ScalarAsync(Identity));
        Assert.Equal(
            ["1000", "1010"],
            await harness.ReadAsync("SELECT stars FROM repositories.star_snapshots ORDER BY snapshot_date"));
        Assert.Equal(
            harness.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            await harness.ScalarAsync("SELECT max(snapshot_date)::text FROM repositories.star_snapshots"));
    }

    [Fact]
    public async Task APausedRepositoryThatHasNotGrownEnoughStaysPaused()
    {
        var repository = CollectionHarness.Repository(1);
        await using var harness = await CollectionHarness.CreateAsync(platform, repositories: [repository]);
        await harness.RunAsync();
        await harness.PauseAsync("project-1");

        harness.StandIn.State.Repositories = [repository with { Stars = 1009 }];
        harness.Clock.Advance(TimeSpan.FromDays(1));
        await harness.RunAsync();

        Assert.Equal("paused", await harness.ScalarAsync("SELECT state FROM repositories.repositories"));
    }

    [Fact]
    public async Task AtTheCapAReturningRepositoryTakesThePlaceOfTheSlowestGrowing()
    {
        var first = CollectionHarness.Repository(1);
        var second = CollectionHarness.Repository(2);
        var third = CollectionHarness.Repository(3);
        await using var harness = await CollectionHarness.CreateAsync(
            platform,
            new Dictionary<string, string?>(StringComparer.Ordinal) { ["Repositories:Discovery:Cap"] = "2" },
            [first, second]);
        await harness.RunAsync();
        await harness.PauseAsync("project-1");
        harness.StandIn.State.Repositories = [second, third];
        harness.Clock.Advance(TimeSpan.FromDays(1));
        await harness.RunAsync();
        await harness.ExecuteAsync(
            "UPDATE repositories.repositories SET first_tracked_on = current_date - 40 WHERE state = 'active'");
        // Repository 2 gained 500 stars in the last 30 days, repository 3 none.
        await InsertBaselinesAsync(harness);

        harness.StandIn.State.Repositories = [first with { Stars = 1010 }, second, third];
        harness.Clock.Advance(TimeSpan.FromDays(1));
        await harness.RunAsync();

        Assert.Equal(
            ["project-1 active", "project-2 active", "project-3 paused"],
            await harness.ReadAsync("SELECT name || ' ' || state FROM repositories.repositories ORDER BY name"));
    }

    [Fact]
    public async Task AReturningRepositoryIsSkippedWhenNothingCanGiveUpItsPlace()
    {
        var first = CollectionHarness.Repository(1);
        var second = CollectionHarness.Repository(2);
        await using var harness = await CollectionHarness.CreateAsync(
            platform,
            new Dictionary<string, string?>(StringComparer.Ordinal) { ["Repositories:Discovery:Cap"] = "1" },
            [first]);
        await harness.RunAsync();
        await harness.PauseAsync("project-1");
        harness.StandIn.State.Repositories = [second];
        harness.Clock.Advance(TimeSpan.FromDays(1));
        await harness.RunAsync();

        harness.StandIn.State.Repositories = [first with { Stars = 1010 }, second];
        harness.Clock.Advance(TimeSpan.FromDays(1));
        await harness.RunAsync();

        Assert.Equal(
            ["project-1 paused", "project-2 active"],
            await harness.ReadAsync("SELECT name || ' ' || state FROM repositories.repositories ORDER BY name"));
    }

    [Fact]
    public async Task AListedRepositoryStaysExcludedAfterItIsRenamedAndTakesNoPlace()
    {
        var listed = CollectionHarness.Repository(1, stars: 2000);
        var other = CollectionHarness.Repository(2);
        await using var harness = await CollectionHarness.CreateAsync(
            platform,
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["Repositories:Discovery:Cap"] = "1",
                ["Repositories:ExcludedRepositories:0"] = "test-owner/project-1",
            },
            [listed, other]);
        await harness.RunAsync();

        harness.StandIn.State.Repositories = [listed with { Name = "renamed", PreviousName = "project-1" }, other];
        harness.Clock.Advance(TimeSpan.FromDays(1));
        await harness.RunAsync();

        Assert.Equal(
            ["R_test_1 excluded", "R_test_2 active"],
            await harness.ReadAsync(
                "SELECT github_node_id || ' ' || state FROM repositories.repositories ORDER BY github_node_id"));
    }

    [Fact]
    public async Task APausedRepositoryThatIsListedNeverResumesEvenUnderANewName()
    {
        var repository = CollectionHarness.Repository(1);
        await using var before = await CollectionHarness.CreateAsync(platform, repositories: [repository]);
        await before.RunAsync();
        await before.PauseAsync("project-1");
        await using var after = await CollectionHarness.CreateAsync(
            platform,
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["Repositories:ExcludedRepositories:0"] = "test-owner/project-1",
            },
            [repository],
            empty: false);
        after.Clock.Advance(TimeSpan.FromDays(1));
        await after.RunAsync();

        after.StandIn.State.Repositories =
            [repository with { Name = "renamed", PreviousName = "project-1", Stars = 2000 }];
        after.Clock.Advance(TimeSpan.FromDays(1));
        await after.RunAsync();

        Assert.Equal("excluded", await after.ScalarAsync("SELECT state FROM repositories.repositories"));
    }

    [Fact]
    public async Task TheCapIsNeverPassedAndTheMostStarredGetThePlaces()
    {
        await using var harness = await CollectionHarness.CreateAsync(
            platform,
            new Dictionary<string, string?>(StringComparer.Ordinal) { ["Repositories:Discovery:Cap"] = "120" },
            [.. Enumerable.Range(1, 230).Select(number => CollectionHarness.Repository(number, stars: 1000 + number))]);

        await harness.RunAsync();

        Assert.Equal("120", await harness.ScalarAsync("SELECT count(*) FROM repositories.repositories"));
        Assert.Equal("1111", await harness.ScalarAsync("SELECT min(stars) FROM repositories.repositories"));
    }

    [Fact]
    public async Task ARepositoryReportedGoneKeepsItsPlaceUnderTheCapUntilItCanNoLongerReturn()
    {
        var first = CollectionHarness.Repository(1);
        var second = CollectionHarness.Repository(2);
        await using var harness = await CollectionHarness.CreateAsync(
            platform,
            new Dictionary<string, string?>(StringComparer.Ordinal) { ["Repositories:Discovery:Cap"] = "1" },
            [first]);
        await harness.RunAsync();

        // The first disappears; the sweep marks it gone, and the next day another candidate shows up.
        harness.StandIn.State.Repositories = [];
        harness.Clock.Advance(TimeSpan.FromDays(1));
        await harness.RunAsync();
        harness.StandIn.State.Repositories = [second];
        harness.Clock.Advance(TimeSpan.FromDays(1));
        await harness.RunAsync();
        harness.StandIn.State.Repositories = [first, second];
        harness.Clock.Advance(TimeSpan.FromDays(1));
        await harness.RunAsync();

        Assert.Equal(
            ["project-1 active"],
            await harness.ReadAsync("SELECT name || ' ' || state FROM repositories.repositories"));
    }

    [Fact]
    public async Task AtTheCapANewCandidateTakesThePlaceOfTheSlowestGrowingUnrankedRepository()
    {
        var existing = Enumerable.Range(1, 3).Select(number => CollectionHarness.Repository(number, stars: 1000)).ToArray();
        await using var harness = await CollectionHarness.CreateAsync(
            platform,
            new Dictionary<string, string?>(StringComparer.Ordinal) { ["Repositories:Discovery:Cap"] = "3" },
            existing);
        await harness.RunAsync();

        // Tracked for 40 days: repository 1 gained 5 stars in the last 30, repository 2 gained 500 and
        // repository 3 none, but 3 once held a ranked place.
        await harness.ExecuteAsync("UPDATE repositories.repositories SET first_tracked_on = current_date - 40");
        await InsertBaselinesAsync(harness);
        await harness.ExecuteAsync(
            """
            WITH run AS (
                INSERT INTO repositories.ranking_runs (id, period, as_of, baseline_date, eligible_count, computed_at)
                VALUES (uuidv7(), 'day', current_date, current_date - 1, 1, now()) RETURNING id)
            INSERT INTO repositories.ranking_entries (id, run_id, rank, repository_id, stars_start, stars_end, gain)
            SELECT uuidv7(), run.id, 1, r.id, 999, 1000, 1
            FROM run, repositories.repositories r WHERE r.name = 'project-3'
            """);

        harness.StandIn.State.Repositories = [.. existing, CollectionHarness.Repository(4, stars: 800)];
        harness.Clock.Advance(TimeSpan.FromDays(1));
        await harness.RunAsync();

        Assert.Equal(
            ["project-1 paused", "project-2 active", "project-3 active", "project-4 active"],
            await harness.ReadAsync("SELECT name || ' ' || state FROM repositories.repositories ORDER BY name"));
    }

    // The baselines lie 31 days back, in a partition the test makes if the month has none.
    private static async Task InsertBaselinesAsync(CollectionHarness harness)
    {
        var day = harness.Today.AddDays(-31);
        var month = new DateOnly(day.Year, day.Month, 1);
        await harness.ExecuteAsync(FormattableString.Invariant(
            $"CREATE TABLE IF NOT EXISTS repositories.star_snapshots_y{month:yyyy}m{month:MM} PARTITION OF repositories.star_snapshots FOR VALUES FROM ('{month:yyyy-MM-dd}') TO ('{month.AddMonths(1):yyyy-MM-dd}')"))
            .ConfigureAwait(false);
        await harness.ExecuteAsync(FormattableString.Invariant(
            $"""
             INSERT INTO repositories.star_snapshots (id, repository_id, snapshot_date, captured_at, stars, forks)
             SELECT uuidv7(), id, '{day:yyyy-MM-dd}', now(),
                    stars - CASE name WHEN 'project-1' THEN 5 WHEN 'project-2' THEN 500 ELSE 0 END, 1
             FROM repositories.repositories
             """)).ConfigureAwait(false);
    }
}
