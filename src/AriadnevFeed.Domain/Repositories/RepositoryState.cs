namespace AriadnevFeed.Domain.Repositories;

public enum RepositoryState
{
    /// <summary>Read by every daily sweep.</summary>
    Active,

    /// <summary>No longer collected for lack of growth; its history is kept.</summary>
    Paused,

    /// <summary>Removed by the configured exclusion list.</summary>
    Excluded,

    /// <summary>GitHub reports the repository as not found.</summary>
    Gone,
}
