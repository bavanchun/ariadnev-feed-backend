using AriadnevFeed.Domain.Repositories;

namespace AriadnevFeed.Application.Repositories;

/// <summary>One repository as GitHub answered it.</summary>
public sealed record GitHubRepositoryData(
    string NodeId,
    RepositoryMetadata Metadata,
    bool IsDisabled,
    bool IsMirror);
