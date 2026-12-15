using AriadnevFeed.Domain.Repositories;

namespace AriadnevFeed.Application.Repositories.Queries;

/// <summary>
/// A published ranking run. <see cref="SnapshotAt"/> is when the latest closing count of its reachable rows was read,
/// null when it has none; <see cref="TrackedCount"/> is how many repositories have a count for <see cref="AsOf"/>.
/// </summary>
public sealed record RankingRunRow(
    Guid RunId,
    RankingPeriod Period,
    DateOnly AsOf,
    DateOnly BaselineDate,
    int EligibleCount,
    int TrackedCount,
    DateTimeOffset PublishedAt,
    DateTimeOffset? SnapshotAt);
