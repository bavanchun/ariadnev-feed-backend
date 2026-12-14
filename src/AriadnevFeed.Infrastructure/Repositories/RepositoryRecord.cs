namespace AriadnevFeed.Infrastructure.Repositories;

internal sealed class RepositoryRecord
{
    public Guid Id { get; set; }
    public string GitHubNodeId { get; set; } = string.Empty;
    public string Owner { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string FullNameKey { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string? PrimaryLanguage { get; set; }
    public string[] Topics { get; set; } = [];
    public string? LicenceSpdx { get; set; }
    public string? Homepage { get; set; }
    public bool IsFork { get; set; }
    public bool IsArchived { get; set; }
    public int Stars { get; set; }
    public int Forks { get; set; }
    public DateTimeOffset GitHubCreatedAt { get; set; }
    public DateOnly FirstTrackedOn { get; set; }
    public DateOnly? LastSnapshotOn { get; set; }
    public string State { get; set; } = string.Empty;
    public DateTimeOffset StateChangedAt { get; set; }
    public string DiscoveredVia { get; set; } = string.Empty;
}
