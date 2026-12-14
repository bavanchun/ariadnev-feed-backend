namespace AriadnevFeed.Domain.Repositories;

/// <summary>
/// What makes a repository rank in a window, in which order, and when a day's rankings may be published. The
/// ranking query states the same eligibility and order in SQL, and the integration tests hold the two together.
/// </summary>
public static class RankingRules
{
    /// <summary>How many places of each ranking are stored.</summary>
    public const int Depth = 1000;

    public const int MinimumGain = 1;

    /// <summary>Below this many stars at the window start, a growth percentage means nothing.</summary>
    public const int MinimumStarsForGrowthRatio = 100;

    /// <summary>The share of active repositories that need a star count before the day is ranked.</summary>
    public const double MinimumCoverage = 0.99;

    /// <summary>From this UTC hour the day is ranked with whatever was collected.</summary>
    public const int PublishAnywayFromHour = 6;

    /// <summary>The day whose star counts a window ending on <paramref name="asOf"/> is measured from.</summary>
    public static DateOnly BaselineDate(DateOnly asOf, RankingPeriod period) => asOf.AddDays(-period.Days());

    public static bool IsOverdue(DateOnly asOf, DateTimeOffset now) =>
        now.UtcDateTime >= asOf.ToDateTime(new TimeOnly(PublishAnywayFromHour, 0), DateTimeKind.Utc);

    public static bool CanRank(RepositoryState state) => state is RepositoryState.Active or RepositoryState.Paused;

    /// <summary>
    /// The stars at the window start: the count stored for the baseline day, or zero for a repository that did
    /// not exist then. Otherwise unknown, and nothing is filled in.
    /// </summary>
    public static int? StartingStars(int? baselineStars, DateTimeOffset gitHubCreatedAt, DateOnly baseline) =>
        baselineStars ??
        (gitHubCreatedAt.UtcDateTime >= baseline.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc) ? 0 : null);

    /// <summary>The repository's figures in a window, or null when it does not rank in it.</summary>
    public static RankingFigures? Measure(string fullNameKey, int? starsStart, int starsEnd) =>
        starsStart is { } start && starsEnd - start >= MinimumGain
            ? new RankingFigures(fullNameKey, start, starsEnd)
            : null;

    /// <summary>Best first: the gain, then the growth percentage (none last), then the name.</summary>
    public static IOrderedEnumerable<RankingFigures> Order(IEnumerable<RankingFigures> figures) => figures
        .OrderByDescending(entry => entry.Gain)
        .ThenByDescending(entry => entry.GrowthRatio ?? decimal.MinValue)
        .ThenBy(entry => entry.FullNameKey, StringComparer.Ordinal);
}
