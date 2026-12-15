namespace AriadnevFeed.Application.Repositories.Queries;

/// <summary>A place in one stored ranking run. A page continues after <see cref="Rank"/> of the same run.</summary>
public sealed record RankingPosition(Guid RunId, int Rank);
