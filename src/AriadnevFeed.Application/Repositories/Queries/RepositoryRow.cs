using AriadnevFeed.Domain.Repositories;

namespace AriadnevFeed.Application.Repositories.Queries;

/// <summary>A stored repository, found under its current name or a former one.</summary>
public sealed record RepositoryRow(
    RepositorySummaryRow Summary,
    RepositoryState State,
    int Forks,
    string? Licence,
    string? Homepage,
    DateOnly TrackedSince,
    bool Archived,
    DateTimeOffset StateChangedAt);
