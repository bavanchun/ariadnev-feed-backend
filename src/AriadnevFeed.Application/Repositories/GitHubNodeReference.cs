using AriadnevFeed.Domain.Repositories;

namespace AriadnevFeed.Application.Repositories;

/// <summary>A repository asked for by node identifier, with the name it had when last read, so a rename shows.</summary>
public sealed record GitHubNodeReference(string NodeId, RepositoryFullName? KnownName = null);
