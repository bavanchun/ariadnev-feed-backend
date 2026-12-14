using System.Globalization;
using AriadnevFeed.Tests.Support;
using Xunit;

namespace AriadnevFeed.Ingestion.IntegrationTests.Repositories;

public sealed class HousekeepingIntegrationTests(PlatformContainers platform) : IClassFixture<PlatformContainers>
{
    [Fact]
    public async Task ARepositoryWithoutGrowthPausesAndKeepsItsHistory()
    {
        var repositories = Enumerable.Range(1, 3).Select(number => CollectionHarness.Repository(number)).ToArray();
        await using var harness = await CollectionHarness.CreateAsync(platform, repositories: repositories);
        await harness.RunAsync();
        await harness.ExecuteAsync("UPDATE repositories.repositories SET first_tracked_on = current_date - 70");
        await AddSnapshotAsync(harness, "project-1", harness.Today.AddDays(-30), 995);
        await AddSnapshotAsync(harness, "project-2", harness.Today.AddDays(-30), 900);
        await AddSnapshotAsync(harness, "project-3", harness.Today.AddDays(-30), 995);
        await RankAsync(harness, "project-3", harness.Today);

        harness.Clock.Advance(TimeSpan.FromDays(1));
        await harness.RunAsync();

        Assert.Equal(
            ["project-1 paused", "project-2 active", "project-3 active"],
            await harness.ReadAsync("SELECT name || ' ' || state FROM repositories.repositories ORDER BY name"));
        Assert.Equal(
            "3",
            await harness.ScalarAsync(
                "SELECT count(*) FROM repositories.star_snapshots s JOIN repositories.repositories r ON r.id = s.repository_id WHERE r.name = 'project-1'"));
    }

    [Fact]
    public async Task APlaceInARankingOlderThanTheGainWindowNoLongerKeepsARepositoryCollected()
    {
        var repositories = Enumerable.Range(1, 2).Select(number => CollectionHarness.Repository(number)).ToArray();
        await using var harness = await CollectionHarness.CreateAsync(platform, repositories: repositories);
        await harness.RunAsync();
        await harness.ExecuteAsync("UPDATE repositories.repositories SET first_tracked_on = current_date - 70");
        await AddSnapshotAsync(harness, "project-1", harness.Today.AddDays(-30), 995);
        await AddSnapshotAsync(harness, "project-2", harness.Today.AddDays(-30), 995);
        // Housekeeping runs the next day, whose gain window starts 29 days before today.
        await RankAsync(harness, "project-1", harness.Today.AddDays(-30));
        await RankAsync(harness, "project-2", harness.Today.AddDays(-29));

        harness.Clock.Advance(TimeSpan.FromDays(1));
        await harness.RunAsync();

        Assert.Equal(
            ["project-1 paused", "project-2 active"],
            await harness.ReadAsync("SELECT name || ' ' || state FROM repositories.repositories ORDER BY name"));
    }

    [Fact]
    public async Task SnapshotsOfARepositoryGoneForThirtyDaysAreDeleted()
    {
        var repositories = new[] { CollectionHarness.Repository(1), CollectionHarness.Repository(2) };
        await using var harness = await CollectionHarness.CreateAsync(platform, repositories: repositories);
        await harness.RunAsync();
        await MarkGoneAsync(harness, "project-1", daysAgo: 28);
        await MarkGoneAsync(harness, "project-2", daysAgo: 31);
        harness.StandIn.State.Repositories = [];

        harness.Clock.Advance(TimeSpan.FromDays(1));
        await harness.RunAsync();

        Assert.Equal(
            ["project-1"],
            await harness.ReadAsync(
                "SELECT r.name FROM repositories.star_snapshots s JOIN repositories.repositories r ON r.id = s.repository_id"));
    }

    [Fact]
    public async Task MonthsOlderThanThirteenKeepOnlyTheirMondays()
    {
        await using var harness = await CollectionHarness.CreateAsync(
            platform, repositories: [CollectionHarness.Repository(1)]);
        await harness.RunAsync();
        var old = new DateOnly(harness.Today.Year, harness.Today.Month, 1).AddMonths(-15);
        var recent = old.AddMonths(3);
        foreach (var month in new[] { old, recent })
        {
            await harness.ExecuteAsync(FormattableString.Invariant(
                $"CREATE TABLE IF NOT EXISTS repositories.star_snapshots_y{month:yyyy}m{month:MM} PARTITION OF repositories.star_snapshots FOR VALUES FROM ('{month:yyyy-MM-dd}') TO ('{month.AddMonths(1):yyyy-MM-dd}')"));
            for (var day = month; day < month.AddDays(14); day = day.AddDays(1))
            {
                await AddSnapshotAsync(harness, "project-1", day, 1);
            }
        }

        harness.Clock.Advance(TimeSpan.FromDays(1));
        await harness.RunAsync();

        Assert.Equal(
            ["1", "1"],
            await harness.ReadAsync(FormattableString.Invariant(
                $"SELECT EXTRACT(ISODOW FROM snapshot_date) FROM repositories.star_snapshots WHERE snapshot_date < '{old.AddMonths(1):yyyy-MM-dd}'")));
        Assert.Equal(
            "14",
            await harness.ScalarAsync(FormattableString.Invariant(
                $"SELECT count(*) FROM repositories.star_snapshots WHERE snapshot_date >= '{recent:yyyy-MM-dd}' AND snapshot_date < '{recent.AddMonths(1):yyyy-MM-dd}'")));
    }

    [Fact]
    public async Task ATrackedRepositoryAddedToTheExclusionListStopsBeingCollected()
    {
        var repository = CollectionHarness.Repository(1);
        await using var before = await CollectionHarness.CreateAsync(platform, repositories: [repository]);
        await before.RunAsync();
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

        Assert.Equal("excluded", await after.ScalarAsync("SELECT state FROM repositories.repositories"));
    }

    [Fact]
    public async Task ARepositoryThatResumesIsNotPausedAgainByTheSameDaysUpkeep()
    {
        var repository = CollectionHarness.Repository(1);
        await using var harness = await CollectionHarness.CreateAsync(platform, repositories: [repository]);
        await harness.RunAsync();
        await harness.PauseAsync("project-1");
        await AddSnapshotAsync(harness, "project-1", harness.Today.AddDays(-40), 1000);

        harness.StandIn.State.Repositories = [repository with { Stars = 1010 }];
        harness.Clock.Advance(TimeSpan.FromDays(1));
        await harness.RunAsync();

        Assert.Equal("succeeded", await harness.JobAsync("housekeeping"));
        Assert.Equal("active", await harness.ScalarAsync("SELECT state FROM repositories.repositories"));
    }

    [Fact]
    public async Task ARepositoryListedUnderAFormerNameStopsBeingCollected()
    {
        var repository = CollectionHarness.Repository(1);
        var renamed = repository with { Name = "renamed", PreviousName = "project-1" };
        await using var before = await CollectionHarness.CreateAsync(platform, repositories: [repository]);
        await before.RunAsync();
        before.StandIn.State.Repositories = [renamed];
        before.Clock.Advance(TimeSpan.FromDays(1));
        await before.RunAsync();
        await using var after = await CollectionHarness.CreateAsync(
            platform,
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["Repositories:ExcludedRepositories:0"] = "test-owner/project-1",
            },
            [renamed],
            empty: false);

        after.Clock.Advance(TimeSpan.FromDays(2));
        await after.RunAsync();

        Assert.Equal(
            "renamed excluded",
            await after.ScalarAsync("SELECT name || ' ' || state FROM repositories.repositories"));
    }

    private static Task MarkGoneAsync(CollectionHarness harness, string name, int daysAgo) => harness.ExecuteAsync(
        FormattableString.Invariant(
            $"UPDATE repositories.repositories SET state = 'gone', state_changed_at = '{harness.Clock.GetUtcNow().AddDays(-daysAgo):O}' WHERE name = '{name}'"));

    private static Task AddSnapshotAsync(CollectionHarness harness, string name, DateOnly day, int stars)
    {
        var month = new DateOnly(day.Year, day.Month, 1);
        return harness.ExecuteAsync(string.Create(
            CultureInfo.InvariantCulture,
            $"""
             CREATE TABLE IF NOT EXISTS repositories.star_snapshots_y{month:yyyy}m{month:MM} PARTITION OF repositories.star_snapshots
                 FOR VALUES FROM ('{month:yyyy-MM-dd}') TO ('{month.AddMonths(1):yyyy-MM-dd}');
             INSERT INTO repositories.star_snapshots (id, repository_id, snapshot_date, captured_at, stars, forks)
             SELECT uuidv7(), id, '{day:yyyy-MM-dd}', now(), {stars}, 1 FROM repositories.repositories WHERE name = '{name}'
             """));
    }

    private static Task RankAsync(CollectionHarness harness, string name, DateOnly asOf) => harness.ExecuteAsync(
        FormattableString.Invariant(
        $"""
         WITH run AS (
             INSERT INTO repositories.ranking_runs (id, period, as_of, baseline_date, eligible_count, computed_at)
             VALUES (uuidv7(), 'week', '{asOf:yyyy-MM-dd}', '{asOf.AddDays(-7):yyyy-MM-dd}', 1, now()) RETURNING id)
         INSERT INTO repositories.ranking_entries (id, run_id, rank, repository_id, stars_start, stars_end, gain)
         SELECT uuidv7(), run.id, 1, r.id, 999, 1000, 1 FROM run, repositories.repositories r WHERE r.name = '{name}'
         """));
}
