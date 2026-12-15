namespace AriadnevFeed.Application.Repositories.Queries;

/// <summary>A ranked repository. <see cref="GrowthRatio"/> is null when the starting count is too small to mean anything.</summary>
public sealed record RankingEntryView(
    int Rank,
    int? PreviousRank,
    int Gain,
    decimal? GrowthRatio,
    int StarsStart,
    int StarsEnd,
    RepositorySummaryView Repository);
