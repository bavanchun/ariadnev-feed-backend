namespace AriadnevFeed.Application.Repositories.Queries;

/// <summary>One page of a published ranking. <see cref="Next"/> is null on the last reachable page.</summary>
public sealed record RankingPage(RankingView Ranking, IReadOnlyList<RankingEntryView> Entries, RankingPosition? Next);
