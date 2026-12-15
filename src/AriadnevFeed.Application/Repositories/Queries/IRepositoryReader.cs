using AriadnevFeed.Domain.Repositories;

namespace AriadnevFeed.Application.Repositories.Queries;

/// <summary>
/// Reads for the public API. Each method is one database command, so a request costs the same number of round
/// trips whatever the page size. Only repositories in a <see cref="PublicRepositories.ShownStateKeys"/> state are
/// listed; a lookup returns any state and the caller decides.
/// </summary>
public interface IRepositoryReader
{
    /// <summary>
    /// The run <paramref name="runId"/> of <paramref name="period"/> when it is published, or the latest published
    /// run of the period when <paramref name="runId"/> is null.
    /// </summary>
    Task<RankingRunRow?> FindPublishedRunAsync(
        RankingPeriod period,
        Guid? runId,
        int reachableRanks,
        CancellationToken cancellationToken);

    /// <summary>The run's stored rows summed by primary language, largest gain first.</summary>
    Task<IReadOnlyList<LanguageGain>> ListLanguageGainsAsync(Guid runId, int take, CancellationToken cancellationToken);

    /// <summary>The run's rows after <paramref name="afterRank"/> up to <paramref name="lastRank"/>, by rank.</summary>
    Task<IReadOnlyList<RankingEntryRow>> ListEntriesAsync(
        Guid runId,
        int afterRank,
        int lastRank,
        int take,
        CancellationToken cancellationToken);

    /// <summary>The stored counts of each repository inside its own window.</summary>
    Task<IReadOnlyList<DailyStars>> ListDailyStarsAsync(
        IReadOnlyList<StarsWindow> windows,
        CancellationToken cancellationToken);

    /// <summary>The repository named <paramref name="fullNameKey"/> now, or else formerly.</summary>
    Task<RepositoryRow?> FindRepositoryAsync(string fullNameKey, CancellationToken cancellationToken);

    /// <summary>The week rankings published over the <paramref name="days"/> days ending on the latest one.</summary>
    Task<IReadOnlyList<WeeklyPlace>> ListWeeklyPlacesAsync(
        Guid repositoryId,
        int days,
        CancellationToken cancellationToken);

    /// <summary>
    /// Other repositories in the latest published week ranking that share a topic, then those of the same
    /// language, each by week gain.
    /// </summary>
    Task<IReadOnlyList<RepositorySummaryRow>> ListRelatedAsync(
        Guid repositoryId,
        IReadOnlyList<string> topics,
        string? language,
        int take,
        CancellationToken cancellationToken);

    /// <summary>The <paramref name="take"/> most recent ranking publications, newest first.</summary>
    Task<IReadOnlyList<RankingPublicationRow>> ListLatestPublicationsAsync(int take, CancellationToken cancellationToken);

    Task<StarHistoryRows> ListStarHistoryAsync(
        Guid repositoryId,
        DateOnly firstDay,
        DateOnly lastDay,
        CancellationToken cancellationToken);
}
