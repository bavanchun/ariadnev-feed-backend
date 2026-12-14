namespace AriadnevFeed.Application.Repositories;

public enum GitHubReadStatus
{
    /// <summary>GitHub returned the repository under the name asked for.</summary>
    Found,

    /// <summary>GitHub returned the repository under another name.</summary>
    Renamed,

    /// <summary>GitHub reported it as not found: deleted or made private.</summary>
    Missing,

    /// <summary>GitHub answered with something else, which says nothing about whether the repository exists.</summary>
    Unavailable,
}
