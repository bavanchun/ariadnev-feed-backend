namespace AriadnevFeed.Application.Repositories;

/// <summary>
/// Ranks and publishes the windows ending on <see cref="AsOf"/>. <see cref="Late"/> says the day is published
/// without the coverage it should have.
/// </summary>
public sealed record ComputeRankings(
    DateOnly AsOf,
    DateTimeOffset Now,
    bool Late,
    IReadOnlySet<string> ExcludedKeys) : ICommand;
