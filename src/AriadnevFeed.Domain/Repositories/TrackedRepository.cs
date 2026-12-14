namespace AriadnevFeed.Domain.Repositories;

/// <summary>A repository whose star count is collected. The GitHub node identifier stays the same across renames.</summary>
public sealed class TrackedRepository
{
    private TrackedRepository(
        Guid id,
        string gitHubNodeId,
        RepositoryMetadata metadata,
        DiscoverySource discoveredVia,
        DateTimeOffset now)
    {
        Id = id;
        GitHubNodeId = gitHubNodeId;
        Metadata = metadata;
        DiscoveredVia = discoveredVia;
        FirstTrackedOn = DateOnly.FromDateTime(now.UtcDateTime);
        State = RepositoryState.Active;
        StateChangedAt = now.ToUniversalTime();
    }

    public Guid Id { get; }
    public string GitHubNodeId { get; }
    public RepositoryMetadata Metadata { get; }
    public DiscoverySource DiscoveredVia { get; }
    public DateOnly FirstTrackedOn { get; }
    public RepositoryState State { get; }
    public DateTimeOffset StateChangedAt { get; }

    public static TrackedRepository Track(
        Guid id,
        string gitHubNodeId,
        RepositoryMetadata metadata,
        DiscoverySource discoveredVia,
        DateTimeOffset now)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("Repository identifier cannot be empty.", nameof(id));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(gitHubNodeId);
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentOutOfRangeException.ThrowIfNegative(metadata.Stars, nameof(metadata));
        ArgumentOutOfRangeException.ThrowIfNegative(metadata.Forks, nameof(metadata));

        return new TrackedRepository(id, gitHubNodeId, metadata, discoveredVia, now);
    }
}
