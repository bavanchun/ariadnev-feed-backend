namespace AriadnevFeed.Application.Repositories;

public static class JobOutcomes
{
    public const string Succeeded = "succeeded";

    /// <summary>Part of the work is left; the run is tried again after a pause.</summary>
    public const string Incomplete = "incomplete";

    public const string Failed = "failed";

    /// <summary>The host stopped during the run; the next host takes it over at once.</summary>
    public const string Interrupted = "interrupted";
}
