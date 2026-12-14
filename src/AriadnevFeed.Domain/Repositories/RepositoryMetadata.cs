namespace AriadnevFeed.Domain.Repositories;

/// <summary>What GitHub publishes about a repository at one reading.</summary>
public sealed record RepositoryMetadata(
    RepositoryFullName FullName,
    string? Description,
    string? PrimaryLanguage,
    IReadOnlyList<string> Topics,
    string? LicenceSpdx,
    string? Homepage,
    bool IsFork,
    bool IsArchived,
    int Stars,
    int Forks,
    DateTimeOffset GitHubCreatedAt);
