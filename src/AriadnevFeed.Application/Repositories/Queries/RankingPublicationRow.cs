using AriadnevFeed.Domain.Repositories;

namespace AriadnevFeed.Application.Repositories.Queries;

/// <summary>A publication of the rankings of <see cref="AsOf"/>, its periods in their natural order.</summary>
public sealed record RankingPublicationRow(
    DateOnly AsOf,
    IReadOnlyList<RankingPeriod> Periods,
    DateTimeOffset PublishedAt);
