using AriadnevFeed.Domain.Repositories;

namespace AriadnevFeed.Application.Repositories.Queries;

public sealed record RankingView(
    RankingPeriod Period,
    DateOnly AsOf,
    DateOnly WindowStart,
    DateTimeOffset? SnapshotAt,
    DateTimeOffset PublishedAt,
    int EligibleCount,
    int TrackedCount,
    IReadOnlyList<LanguageGain> Languages);
