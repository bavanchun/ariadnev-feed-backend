namespace AriadnevFeed.Application.Repositories.Queries;

/// <summary>
/// One published week ranking and the repository's place in its stored rows; <see cref="Rank"/> is null when it
/// was not among them.
/// </summary>
public sealed record WeeklyPlace(DateOnly AsOf, int? Rank, int? PreviousRank, int EligibleCount);
