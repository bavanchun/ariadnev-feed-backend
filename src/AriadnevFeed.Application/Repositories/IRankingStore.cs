using AriadnevFeed.Domain.Repositories;

namespace AriadnevFeed.Application.Repositories;

public interface IRankingStore
{
    /// <summary>
    /// The active repositories and how many have a star count for <paramref name="day"/>. A repository without
    /// one that became active, admitted or resumed, after the run <paramref name="sweepRunKey"/> of
    /// <paramref name="sweepJob"/> started is left out: that sweep could not be expected to read it.
    /// </summary>
    Task<SweepCoverage> ReadCoverageAsync(
        DateOnly day,
        string sweepJob,
        string sweepRunKey,
        CancellationToken cancellationToken);

    Task<bool> HasSnapshotsAsync(DateOnly day, CancellationToken cancellationToken);

    /// <summary>
    /// Stores the run of one window ending on <paramref name="asOf"/> with its best places, and returns how
    /// many repositories were eligible.
    /// </summary>
    Task<int> AddRunAsync(
        RankingPeriod period,
        DateOnly asOf,
        IReadOnlySet<string> excludedKeys,
        DateTimeOffset computedAt,
        CancellationToken cancellationToken);

    Task AddPublicationAsync(
        DateOnly asOf,
        IReadOnlyList<RankingPeriod> periods,
        DateTimeOffset publishedAt,
        CancellationToken cancellationToken);

    /// <summary>The windows published for the day, or null when the day is not published.</summary>
    Task<IReadOnlyList<string>?> FindPublishedPeriodsAsync(DateOnly asOf, CancellationToken cancellationToken);

    /// <summary>The publication of the latest day, or null before the first one.</summary>
    Task<PublishedRanking?> FindLatestPublicationAsync(CancellationToken cancellationToken);
}
