using AriadnevFeed.Application.Repositories;
using AriadnevFeed.Domain.Repositories;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AriadnevFeed.Infrastructure.Repositories;

/// <summary>Writes run in the caller's unit of work.</summary>
internal sealed class RankingStore(RepositoriesDbContext database) : IRankingStore
{
    public async Task<SweepCoverage> ReadCoverageAsync(
        DateOnly day,
        string sweepJob,
        string sweepRunKey,
        CancellationToken cancellationToken)
    {
        var active = RepositoryState.Active.ToKey();
        var rows = await database.Database
            .SqlQuery<CoverageRow>(
                $"""
                 SELECT count(*)::integer AS "Active",
                        (count(*) FILTER (WHERE r.last_snapshot_on >= {day}))::integer AS "Snapshotted"
                 FROM repositories.repositories r
                 WHERE r.state = {active}
                   AND (r.last_snapshot_on >= {day} OR NOT EXISTS (
                       SELECT 1 FROM repositories.job_runs j
                       WHERE j.job = {sweepJob} AND j.run_key = {sweepRunKey} AND r.state_changed_at > j.started_at))
                 """)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return new SweepCoverage(rows[0].Active, rows[0].Snapshotted);
    }

    public Task<bool> HasSnapshotsAsync(DateOnly day, CancellationToken cancellationToken) =>
        database.StarSnapshots.AnyAsync(row => row.SnapshotDate == day, cancellationToken);

    public async Task<int> AddRunAsync(
        RankingPeriod period,
        DateOnly asOf,
        IReadOnlySet<string> excludedKeys,
        DateTimeOffset computedAt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(excludedKeys);
        var baseline = RankingRules.BaselineDate(asOf, period);
        string[] states = [.. Enum.GetValues<RepositoryState>().Where(RankingRules.CanRank).Select(state => state.ToKey())];
        object[] parameters =
        [
            new NpgsqlParameter<Guid>("runId", Guid.CreateVersion7()),
            new NpgsqlParameter<Guid[]>("entryIds", [.. Enumerable.Range(0, RankingRules.Depth).Select(_ => Guid.CreateVersion7())]),
            new NpgsqlParameter<string>("period", period.ToKey()),
            new NpgsqlParameter<DateOnly>("asOf", asOf),
            new NpgsqlParameter<DateOnly>("previousAsOf", asOf.AddDays(-1)),
            new NpgsqlParameter<DateOnly>("baseline", baseline),
            new NpgsqlParameter<DateTimeOffset>(
                "windowStart", new DateTimeOffset(baseline.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)),
            new NpgsqlParameter<DateTimeOffset>("computedAt", computedAt.ToUniversalTime()),
            new NpgsqlParameter<string[]>("states", states),
            new NpgsqlParameter<string[]>("excluded", [.. excludedKeys]),
            new NpgsqlParameter<int>("minimumGain", RankingRules.MinimumGain),
            new NpgsqlParameter<int>("minimumStarsForRatio", RankingRules.MinimumStarsForGrowthRatio),
            new NpgsqlParameter<int>("depth", RankingRules.Depth),
        ];

        // Read as a list: the statement writes, so nothing may be composed around it.
        var eligible = await database.Database
            .SqlQueryRaw<int>(RankingQueries.ComputeRun, parameters)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return eligible[0];
    }

    public async Task AddPublicationAsync(
        DateOnly asOf,
        IReadOnlyList<RankingPeriod> periods,
        DateTimeOffset publishedAt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(periods);
        var entry = database.RankingPublications.Add(new RankingPublicationRecord
        {
            Id = Guid.CreateVersion7(),
            AsOf = asOf,
            Periods = [.. periods.Select(period => period.ToKey())],
            PublishedAt = publishedAt.ToUniversalTime(),
        });
        await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        entry.State = EntityState.Detached;
    }

    public async Task<IReadOnlyList<string>?> FindPublishedPeriodsAsync(
        DateOnly asOf,
        CancellationToken cancellationToken) =>
        await database.RankingPublications
            .Where(row => row.AsOf == asOf)
            .Select(row => row.Periods)
            .SingleOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

    public Task<PublishedRanking?> FindLatestPublicationAsync(CancellationToken cancellationToken) =>
        database.RankingPublications
            .OrderByDescending(row => row.AsOf)
            .Select(row => new PublishedRanking(row.AsOf, row.PublishedAt))
            .FirstOrDefaultAsync(cancellationToken);

    private sealed class CoverageRow
    {
        public int Active { get; init; }
        public int Snapshotted { get; init; }
    }
}
