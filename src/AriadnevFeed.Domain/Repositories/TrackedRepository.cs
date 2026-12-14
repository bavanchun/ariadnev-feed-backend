namespace AriadnevFeed.Domain.Repositories;

/// <summary>A repository whose star count is collected. The GitHub node identifier stays the same across renames.</summary>
public sealed class TrackedRepository
{
    private TrackedRepository(
        Guid id,
        string gitHubNodeId,
        RepositoryMetadata metadata,
        DiscoverySource discoveredVia,
        RepositoryState state,
        DateTimeOffset now)
    {
        Id = id;
        GitHubNodeId = gitHubNodeId;
        Metadata = metadata;
        DiscoveredVia = discoveredVia;
        FirstTrackedOn = DateOnly.FromDateTime(now.UtcDateTime);
        State = state;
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
        DateTimeOffset now) =>
        Create(id, gitHubNodeId, metadata, discoveredVia, RepositoryState.Active, now);

    /// <summary>
    /// A listed repository that was never tracked. It is kept so that the exclusion holds under a later name,
    /// is never read and takes no place under the cap.
    /// </summary>
    public static TrackedRepository Excluded(
        Guid id,
        string gitHubNodeId,
        RepositoryMetadata metadata,
        DiscoverySource discoveredVia,
        DateTimeOffset now) =>
        Create(id, gitHubNodeId, metadata, discoveredVia, RepositoryState.Excluded, now);

    private static TrackedRepository Create(
        Guid id,
        string gitHubNodeId,
        RepositoryMetadata metadata,
        DiscoverySource discoveredVia,
        RepositoryState state,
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

        return new TrackedRepository(id, gitHubNodeId, metadata, discoveredVia, state, now);
    }
}
