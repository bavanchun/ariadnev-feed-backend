using AriadnevFeed.Domain.Repositories;

namespace AriadnevFeed.Application.Repositories;

/// <summary>A repository the daily sweep reads.</summary>
public sealed record SweepTarget(Guid Id, string NodeId, RepositoryFullName? KnownName);
