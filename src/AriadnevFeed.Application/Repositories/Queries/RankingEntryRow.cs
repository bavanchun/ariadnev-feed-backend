namespace AriadnevFeed.Application.Repositories.Queries;

public sealed record RankingEntryRow(
    int Rank,
    int? PreviousRank,
    int Gain,
    decimal? GrowthRatio,
    int StarsStart,
    int StarsEnd,
    RepositorySummaryRow Repository);
