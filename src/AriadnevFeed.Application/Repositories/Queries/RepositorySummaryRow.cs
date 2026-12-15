namespace AriadnevFeed.Application.Repositories.Queries;

/// <summary>What the reader returns about a repository before its recent star counts are attached.</summary>
public sealed record RepositorySummaryRow(
    Guid Id,
    string Owner,
    string Name,
    string? Description,
    string? Language,
    IReadOnlyList<string> Topics,
    int Stars,
    DateTimeOffset GitHubCreatedAt,
    DateOnly? LastSnapshotOn);
