namespace AriadnevFeed.Application.Repositories.Queries;

public enum StarHistoryOutcome
{
    Found,

    /// <summary>No shown repository has the name.</summary>
    NotFound,

    /// <summary>
    /// The requested window ends after the repository's latest count, or before both its tracking day and its
    /// oldest stored count, so no window the API hands out ends there.
    /// </summary>
    WindowOutOfRange,
}
