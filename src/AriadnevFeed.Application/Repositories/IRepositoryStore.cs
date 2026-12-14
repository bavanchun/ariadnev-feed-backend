using AriadnevFeed.Domain.Repositories;

namespace AriadnevFeed.Application.Repositories;

public interface IRepositoryStore
{
    /// <summary>Holds other admissions back until the current transaction ends, so the cap cannot be passed.</summary>
    Task LockAdmissionAsync(CancellationToken cancellationToken);

    Task<int> CountActiveAsync(CancellationToken cancellationToken);

    /// <summary>
    /// The places under the cap that are spoken for: the active repositories, and those reported gone since
    /// <paramref name="goneSince"/>, which are still read and become active again if GitHub answers for them.
    /// </summary>
    Task<int> CountPlacesTakenAsync(DateTimeOffset goneSince, CancellationToken cancellationToken);

    Task<IReadOnlyDictionary<string, int>> CountByStateAsync(CancellationToken cancellationToken);

    Task<IReadOnlySet<string>> FindTrackedNodeIdsAsync(IReadOnlyList<string> nodeIds, CancellationToken cancellationToken);

    /// <summary>Which of these <c>owner/name</c> keys are a tracked repository's current or former name.</summary>
    Task<IReadOnlySet<string>> FindKnownNamesAsync(IReadOnlyList<string> nameKeys, CancellationToken cancellationToken);

    Task AddAsync(TrackedRepository repository, CancellationToken cancellationToken);

    /// <summary>
    /// Active repositories tracked since <paramref name="trackedBy"/> or before and read on or after
    /// <paramref name="freshSince"/>, with their gain over the star count of <paramref name="baselineOnOrBefore"/>.
    /// </summary>
    Task<IReadOnlyList<RepositoryStanding>> ListStandingsAsync(
        DateOnly trackedBy,
        DateOnly baselineOnOrBefore,
        DateOnly freshSince,
        CancellationToken cancellationToken);

    Task PauseAsync(IReadOnlyList<Guid> repositoryIds, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// The next repositories, by identifier, without a star count for <paramref name="day"/>: the active ones,
    /// and those reported gone since <paramref name="goneSince"/>.
    /// </summary>
    Task<IReadOnlyList<SweepTarget>> ListSweepTargetsAsync(
        DateOnly day,
        DateTimeOffset goneSince,
        Guid after,
        int limit,
        CancellationToken cancellationToken);

    /// <summary>
    /// Stores what GitHub now says. A new name is followed, the old one is kept as an alias, and a repository
    /// that was gone becomes active again.
    /// </summary>
    Task RecordReadingAsync(
        Guid repositoryId,
        RepositoryMetadata metadata,
        DateOnly day,
        DateTimeOffset now,
        CancellationToken cancellationToken);

    Task MarkGoneAsync(Guid repositoryId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Returns how many were written. A repository's first count of a day wins.</summary>
    Task<int> AddSnapshotsAsync(IReadOnlyList<StarCount> counts, CancellationToken cancellationToken);

    Task<SweepCoverage> ReadCoverageAsync(DateOnly day, CancellationToken cancellationToken);

    Task ExcludeAsync(IReadOnlyCollection<string> nameKeys, DateTimeOffset now, CancellationToken cancellationToken);

    Task DeleteSnapshotsOfGoneAsync(DateTimeOffset goneBefore, CancellationToken cancellationToken);

    Task ThinSnapshotsAsync(DateOnly before, DayOfWeek keep, int limit, CancellationToken cancellationToken);
}
