using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text.RegularExpressions;
using AriadnevFeed.Application;
using AriadnevFeed.Application.Repositories;
using AriadnevFeed.Domain.Repositories;
using AriadnevFeed.Infrastructure.Repositories;
using AriadnevFeed.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace AriadnevFeed.Ingestion.IntegrationTests.Repositories;

public sealed partial class RankingComputationIntegrationTests(PlatformContainers platform)
    : IClassFixture<PlatformContainers>
{
    private const string Ranking = "rank";

    /// <summary>Offsets count days back from the as-of day; the history covers offsets 0 to 34.</summary>
    private const int OldestOffset = 34;

    private static readonly string[] RankedStates = ["active", "paused"];

    private static readonly string[] ConfiguredExclusions = ["test-owner/november"];

    private static readonly Seeded[] Fixture =
    [
        new("alpha", End: 2000, Pace: 20),
        new("bravo", End: 800, Pace: 20),
        new("charlie", End: 800, Pace: 20),
        new("oscar", End: 1200, Pace: 20),
        new("delta", End: 90, Pace: 2),
        new("zulua", End: 90, Pace: 2),
        new("zulu-b", End: 90, Pace: 2),
        new("echo", End: 5000, Pace: 0),
        new("foxtrot", End: 5000, Pace: -3),
        // Tracked for a few days only: no count at the start of the longer windows.
        new("golf", End: 3000, Pace: 500, History: 3),
        // Created inside the week: it had no stars before it existed.
        new("hotel", End: 300, Pace: 30, History: 3, CreatedOffset: 5, CreatedAt: "12:00:00"),
        // Created on the first instant of the week window, and on the last instant before it.
        new("india", End: 50, Pace: 5, History: 2, CreatedOffset: 7, CreatedAt: "00:00:00"),
        new("juliet", End: 70, Pace: 7, History: 1, CreatedOffset: 8, CreatedAt: "23:59:59"),
        new("mike", End: 1000, Pace: 1, State: "paused"),
        new("kilo", End: 90000, Pace: 900, State: "excluded"),
        new("lima", End: 90000, Pace: 900, State: "gone"),
        new("november", End: 90000, Pace: 900),
    ];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task EveryWindowRanksTheSeededRepositoriesExactly()
    {
        await using var harness = await CollectionHarness.CreateAsync(platform, repositories: []);
        var today = harness.Today;
        await SeedAsync(harness, today);

        await ComputeAsync(harness, today.AddDays(-1));
        await ComputeAsync(harness, today);

        Assert.Equal(
            [
                "golf 2500-3000 1", "hotel 270-300 2", "bravo 780-800 3", "charlie 780-800 4", "oscar 1180-1200 5",
                "alpha 1980-2000 6", "juliet 63-70 -", "india 45-50 7", "delta 88-90 8", "zulu-b 88-90 9",
                "zulua 88-90 10", "mike 999-1000 11",
            ],
            await PlacesAsync(harness, "day", today));
        Assert.Equal(
            [
                "hotel 0-300", "bravo 660-800", "charlie 660-800", "oscar 1060-1200", "alpha 1860-2000",
                "india 0-50", "delta 76-90", "zulu-b 76-90", "zulua 76-90", "mike 993-1000",
            ],
            await PlacesAsync(harness, "week", today, previous: false));
        Assert.Equal(
            [
                "bravo 200-800", "charlie 200-800", "oscar 600-1200", "alpha 1400-2000", "hotel 0-300",
                "juliet 0-70", "delta 30-90", "zulu-b 30-90", "zulua 30-90", "india 0-50", "mike 970-1000",
            ],
            await PlacesAsync(harness, "month", today, previous: false));
        Assert.Equal(
            ["day 12 1", "week 10 7", "month 11 30"],
            await harness.ReadAsync(FormattableString.Invariant(
                $"SELECT period || ' ' || eligible_count || ' ' || (as_of - baseline_date) FROM repositories.ranking_runs WHERE as_of = '{today:yyyy-MM-dd}' ORDER BY as_of - baseline_date")));
        Assert.Equal(
            "day,week,month",
            await harness.ScalarAsync(FormattableString.Invariant(
                $"SELECT array_to_string(periods, ',') FROM repositories.ranking_publications WHERE as_of = '{today:yyyy-MM-dd}'")));

        // The query and the domain rules decide the same places from the same counts.
        foreach (var period in Enum.GetValues<RankingPeriod>())
        {
            var expected = Expected(today, period)
                .Select(entry => FormattableString.Invariant(
                    $"{entry.FullNameKey} {entry.StarsStart} {entry.StarsEnd} {entry.Gain} {Rounded(entry.GrowthRatio)}"))
                .ToArray();
            var actual = await harness.ReadAsync(FormattableString.Invariant(
                $"""
                 SELECT r.full_name_key || ' ' || e.stars_start || ' ' || e.stars_end || ' ' || e.gain || ' ' ||
                        COALESCE(to_char(round(e.growth_ratio, 10), 'FM999999990.0000000000'), '-')
                 FROM repositories.ranking_entries e
                 JOIN repositories.ranking_runs n ON n.id = e.run_id
                 JOIN repositories.repositories r ON r.id = e.repository_id
                 WHERE n.period = '{period.ToKey()}' AND n.as_of = '{today:yyyy-MM-dd}'
                 ORDER BY e.rank
                 """));
            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public async Task TheMonthIsPublishedOnceItsBaselineHasCountsAndADayIsNeverRankedTwice()
    {
        await using var harness = await CollectionHarness.CreateAsync(platform, repositories: []);
        var today = harness.Today;
        await SeedAsync(harness, today);

        await ComputeAsync(harness, today.AddDays(-5));
        await ComputeAsync(harness, today.AddDays(-4));
        await ComputeAsync(harness, today.AddDays(-4));

        Assert.Equal(
            ["day,week", "day,week,month"],
            await harness.ReadAsync(
                "SELECT array_to_string(periods, ',') FROM repositories.ranking_publications ORDER BY as_of"));
        Assert.Equal("5", await harness.ScalarAsync("SELECT count(*) FROM repositories.ranking_runs"));
    }

    [Fact]
    public async Task ADayBelowTheCoverageWaitsAndIsThenPublishedLateOnce()
    {
        await using var harness = await CollectionHarness.CreateAsync(platform, repositories: []);
        using var late = new CounterProbe("ariadnevfeed.repositories.rankings_late");
        using var published = new CounterProbe("ariadnevfeed.repositories.rankings_published");
        var day = harness.Today.AddDays(1);
        harness.Clock.Advance(TimeSpan.FromHours(15));
        await PrepareDayAsync(harness, day);
        await AddRepositoryAsync(harness, new Seeded("counted", End: 500, Pace: 5), day, offsets: [0, 1]);
        await AddRepositoryAsync(harness, new Seeded("unread", End: 500, Pace: 5), day, offsets: [1]);

        await harness.RunAsync();

        Assert.Equal("incomplete", await harness.JobAsync(Ranking));
        Assert.Equal("coverage=0.5000 active=2 snapshotted=1", await DetailAsync(harness));
        Assert.Equal("0", await harness.ScalarAsync("SELECT count(*) FROM repositories.ranking_publications"));

        harness.Clock.Advance(TimeSpan.FromHours(3) - TimeSpan.FromMinutes(1));
        await harness.RunAsync();
        Assert.Equal("0", await harness.ScalarAsync("SELECT count(*) FROM repositories.ranking_publications"));

        harness.Clock.Advance(TimeSpan.FromMinutes(16));
        await harness.RunAsync();
        harness.Clock.Advance(TimeSpan.FromHours(1));
        await harness.RunAsync();
        // Losing the claim must not publish the day again.
        await harness.ExecuteAsync("DELETE FROM repositories.job_runs WHERE job = 'rank'");
        await harness.RunAsync();

        Assert.Equal("succeeded", await harness.JobAsync(Ranking));
        Assert.Equal("1", await harness.ScalarAsync("SELECT count(*) FROM repositories.ranking_publications"));
        Assert.Equal("1", await harness.ScalarAsync("SELECT count(*) FROM repositories.ranking_runs"));
        Assert.Equal(1, late.Total);
        Assert.Equal(1, published.Total);
    }

    [Fact]
    public async Task ARepositoryAdmittedOrResumedAfterTheSweepDoesNotHoldTheDayBack()
    {
        await using var harness = await CollectionHarness.CreateAsync(platform, repositories: []);
        using var late = new CounterProbe("ariadnevfeed.repositories.rankings_late");
        var day = harness.Today.AddDays(1);
        harness.Clock.Advance(TimeSpan.FromHours(15));
        await PrepareDayAsync(harness, day);
        await AddRepositoryAsync(harness, new Seeded("counted", End: 500, Pace: 5), day, offsets: [0, 1]);
        await AddRepositoryAsync(harness, new Seeded("arrived", End: 500, Pace: 5), day, offsets: []);
        // A resumed repository keeps the history it had before it was paused.
        await AddRepositoryAsync(harness, new Seeded("resumed", End: 500, Pace: 5), day, offsets: [1]);
        await harness.ExecuteAsync(FormattableString.Invariant(
            $"UPDATE repositories.repositories SET state_changed_at = '{harness.Clock.GetUtcNow():O}' WHERE name IN ('arrived', 'resumed')"));

        await harness.RunAsync();

        Assert.Equal("succeeded", await harness.JobAsync(Ranking));
        Assert.Equal("coverage=1.0000 active=1 snapshotted=1 periods=day", await DetailAsync(harness));
        Assert.Equal(0, late.Total);
    }

    [Fact]
    public async Task ADayWithoutAnyCountIsNotPublishedHoweverLate()
    {
        await using var harness = await CollectionHarness.CreateAsync(platform, repositories: []);
        var day = harness.Today.AddDays(1);
        harness.Clock.Advance(TimeSpan.FromDays(1));
        await PrepareDayAsync(harness, day);
        await AddRepositoryAsync(harness, new Seeded("unread", End: 500, Pace: 5), day, offsets: [1]);

        await harness.RunAsync();

        Assert.Equal("incomplete", await harness.JobAsync(Ranking));
        Assert.Equal("0", await harness.ScalarAsync("SELECT count(*) FROM repositories.ranking_publications"));
    }

    [Fact]
    public async Task TheRankingReadsOnlyThePartitionsOfItsTwoDays()
    {
        await using var harness = await CollectionHarness.CreateAsync(platform, repositories: []);
        var today = harness.Today;
        await SeedAsync(harness, today);

        foreach (var period in Enum.GetValues<RankingPeriod>())
        {
            var baseline = RankingRules.BaselineDate(today, period);
            var plan = await ExplainAsync(harness, period, today, baseline);
            string[] expected = [.. new[] { Partition(baseline), Partition(today) }.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

            Assert.Equal(
                expected,
                PartitionName().Matches(plan).Select(match => match.Value).Distinct(StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal),
                StringComparer.Ordinal);
        }
    }

    [GeneratedRegex(@"star_snapshots_y\d{4}m\d{2}", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex PartitionName();

    private static string Partition(DateOnly day) =>
        string.Create(CultureInfo.InvariantCulture, $"star_snapshots_y{day:yyyy}m{day:MM}");

    private static async Task<string> ExplainAsync(
        CollectionHarness harness, RankingPeriod period, DateOnly asOf, DateOnly baseline)
    {
        var command = harness.Database.CreateCommand("EXPLAIN " + RankingQueries.ComputeRun);
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.AddWithValue("runId", Guid.CreateVersion7());
            command.Parameters.AddWithValue("entryIds", new[] { Guid.CreateVersion7() });
            command.Parameters.AddWithValue("period", period.ToKey());
            command.Parameters.AddWithValue("asOf", asOf);
            command.Parameters.AddWithValue("previousAsOf", asOf.AddDays(-1));
            command.Parameters.AddWithValue("baseline", baseline);
            command.Parameters.AddWithValue(
                "windowStart", new DateTimeOffset(baseline.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero));
            command.Parameters.AddWithValue("computedAt", DateTimeOffset.UtcNow);
            command.Parameters.AddWithValue("states", RankedStates);
            command.Parameters.AddWithValue("excluded", Array.Empty<string>());
            command.Parameters.AddWithValue("minimumGain", RankingRules.MinimumGain);
            command.Parameters.AddWithValue("minimumStarsForRatio", RankingRules.MinimumStarsForGrowthRatio);
            command.Parameters.AddWithValue("depth", RankingRules.Depth);
            var reader = await command.ExecuteReaderAsync(Token).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                var lines = new List<string>();
                while (await reader.ReadAsync(Token).ConfigureAwait(false))
                {
                    lines.Add(reader.GetString(0));
                }

                return string.Join('\n', lines);
            }
        }
    }

    private static string Rounded(decimal? ratio) => ratio is { } value
        ? Math.Round(value, 10, MidpointRounding.AwayFromZero).ToString("0.0000000000", CultureInfo.InvariantCulture)
        : "-";

    private static IEnumerable<RankingFigures> Expected(DateOnly asOf, RankingPeriod period)
    {
        var baseline = RankingRules.BaselineDate(asOf, period);
        var offset = period.Days();
        var figures = new List<RankingFigures>();
        foreach (var repository in Fixture)
        {
            var key = "test-owner/" + repository.Name;
            var state = Enum.Parse<RepositoryState>(repository.State, ignoreCase: true);
            if (!RankingRules.CanRank(state) || ConfiguredExclusions.Contains(key, StringComparer.Ordinal))
            {
                continue;
            }

            var start = RankingRules.StartingStars(
                offset <= repository.History ? repository.StarsAt(offset) : null,
                repository.Created(asOf),
                baseline);
            if (RankingRules.Measure(key, start, repository.StarsAt(0)) is { } measured)
            {
                figures.Add(measured);
            }
        }

        return RankingRules.Order(figures);
    }

    private static async Task<string[]> PlacesAsync(
        CollectionHarness harness, string period, DateOnly asOf, bool previous = true)
    {
        var tail = previous ? " || ' ' || COALESCE(e.previous_rank::text, '-')" : string.Empty;
        return await harness.ReadAsync(FormattableString.Invariant(
            $"""
             SELECT r.name || ' ' || e.stars_start || '-' || e.stars_end{tail}
             FROM repositories.ranking_entries e
             JOIN repositories.ranking_runs n ON n.id = e.run_id
             JOIN repositories.repositories r ON r.id = e.repository_id
             WHERE n.period = '{period}' AND n.as_of = '{asOf:yyyy-MM-dd}'
             ORDER BY e.rank
             """)).ConfigureAwait(false);
    }

    private static async Task ComputeAsync(CollectionHarness harness, DateOnly asOf)
    {
        var scope = harness.Services.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            await scope.ServiceProvider.GetRequiredService<Dispatcher>().SendAsync(
                new ComputeRankings(
                    asOf,
                    harness.Clock.GetUtcNow(),
                    Late: false,
                    ConfiguredExclusions.ToHashSet(StringComparer.Ordinal)),
                Token).ConfigureAwait(false);
        }
    }

    private static async Task SeedAsync(CollectionHarness harness, DateOnly today)
    {
        await EnsurePartitionsAsync(harness, today.AddDays(-OldestOffset), today).ConfigureAwait(false);
        foreach (var repository in Fixture)
        {
            await AddRepositoryAsync(
                harness, repository, today, [.. Enumerable.Range(0, repository.History + 1)]).ConfigureAwait(false);
        }
    }

    /// <summary>Marks the day's collection as over, so that only the ranking has work left.</summary>
    private static async Task PrepareDayAsync(CollectionHarness harness, DateOnly day)
    {
        await EnsurePartitionsAsync(harness, day.AddDays(-1), day).ConfigureAwait(false);
        var startedAt = new DateTimeOffset(day.ToDateTime(new TimeOnly(1, 0)), TimeSpan.Zero);
        foreach (var (job, key) in new[]
        {
            ("ensure-partitions", day),
            ("discover-search", day),
            ("discover-archive", day.AddDays(-1)),
            ("snapshot-sweep", day),
            ("housekeeping", day),
        })
        {
            await harness.ExecuteAsync(FormattableString.Invariant(
                $"""
                 INSERT INTO repositories.job_runs (id, job, run_key, started_at, heartbeat_at, finished_at, outcome)
                 VALUES (uuidv7(), '{job}', '{key:yyyy-MM-dd}', '{startedAt:O}', '{startedAt:O}', '{startedAt:O}', 'succeeded')
                 """)).ConfigureAwait(false);
        }
    }

    private static async Task EnsurePartitionsAsync(CollectionHarness harness, DateOnly from, DateOnly through) =>
        Assert.Empty(await harness.Services.GetRequiredService<IPartitionMaintenance>()
            .EnsureAsync(from, through, Token).ConfigureAwait(false));

    private static async Task AddRepositoryAsync(
        CollectionHarness harness, Seeded repository, DateOnly asOf, int[] offsets)
    {
        var last = offsets.Length == 0
            ? "NULL"
            : FormattableString.Invariant($"'{asOf.AddDays(-offsets.Min()):yyyy-MM-dd}'");
        await harness.ExecuteAsync(FormattableString.Invariant(
            $"""
             INSERT INTO repositories.repositories (
                 id, github_node_id, owner, name, full_name_key, topics, is_fork, is_archived, stars, forks,
                 github_created_at, first_tracked_on, last_snapshot_on, state, state_changed_at, discovered_via)
             VALUES (
                 uuidv7(), 'R_{repository.Name}', 'test-owner', '{repository.Name}', 'test-owner/{repository.Name}',
                 ARRAY[]::text[], false, false, {repository.StarsAt(0)}, 1, '{repository.Created(asOf):O}',
                 '{asOf.AddDays(-OldestOffset):yyyy-MM-dd}', {last}, '{repository.State}',
                 '{asOf.AddDays(-OldestOffset):yyyy-MM-dd}T00:00:00Z', 'search')
             """)).ConfigureAwait(false);
        foreach (var offset in offsets)
        {
            await harness.ExecuteAsync(FormattableString.Invariant(
                $"""
                 INSERT INTO repositories.star_snapshots (id, repository_id, snapshot_date, captured_at, stars, forks)
                 SELECT uuidv7(), id, '{asOf.AddDays(-offset):yyyy-MM-dd}', now(), {repository.StarsAt(offset)}, 1
                 FROM repositories.repositories WHERE name = '{repository.Name}'
                 """)).ConfigureAwait(false);
        }
    }

    private static Task<string> DetailAsync(CollectionHarness harness) => harness.ScalarAsync(
        "SELECT detail FROM repositories.job_runs WHERE job = 'rank'");

    /// <summary>One repository of the fixture: its count on the as-of day and what it gained each day before.</summary>
    private sealed record Seeded(
        string Name,
        int End,
        int Pace,
        int History = OldestOffset,
        int? CreatedOffset = null,
        string CreatedAt = "00:00:00",
        string State = "active")
    {
        public int StarsAt(int offset) => End - (Pace * offset);

        public DateTimeOffset Created(DateOnly asOf) => CreatedOffset is { } offset
            ? new DateTimeOffset(
                asOf.AddDays(-offset).ToDateTime(TimeOnly.ParseExact(CreatedAt, "HH:mm:ss", CultureInfo.InvariantCulture)),
                TimeSpan.Zero)
            : new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private sealed class CounterProbe : IDisposable
    {
        private readonly MeterListener _listener = new();
        private long _total;

        public CounterProbe(string instrumentName)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (string.Equals(instrument.Name, instrumentName, StringComparison.Ordinal))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref _total, value));
            _listener.Start();
        }

        public long Total => Interlocked.Read(ref _total);

        public void Dispose() => _listener.Dispose();
    }
}
