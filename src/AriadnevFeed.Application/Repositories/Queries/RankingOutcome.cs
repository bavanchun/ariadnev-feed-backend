namespace AriadnevFeed.Application.Repositories.Queries;

public enum RankingOutcome
{
    Found,

    /// <summary>No publication includes the period yet.</summary>
    NotPublished,

    /// <summary>The position names no published run of the period.</summary>
    UnknownPosition,
}
