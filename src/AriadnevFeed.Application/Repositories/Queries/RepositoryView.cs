namespace AriadnevFeed.Application.Repositories.Queries;

/// <summary>
/// One repository and its figures. <see cref="WeeklyRankHistory"/> ends on the latest published week ranking and
/// <see cref="DailyNetChange"/> on the latest count, both oldest first.
/// </summary>
public sealed record RepositoryView(
    RepositorySummaryView Summary,
    int Forks,
    string? Licence,
    string? Homepage,
    DateOnly TrackedSince,
    bool Archived,
    DateTimeOffset? SnapshotAt,
    DateTimeOffset UpdatedAt,
    WeeklyRankView? WeeklyRank,
    IReadOnlyList<int?> WeeklyRankHistory,
    IReadOnlyList<int?> DailyNetChange,
    IReadOnlyList<RepositorySummaryView> Related);
