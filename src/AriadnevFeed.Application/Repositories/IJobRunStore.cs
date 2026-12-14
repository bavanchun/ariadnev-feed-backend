namespace AriadnevFeed.Application.Repositories;

public interface IJobRunStore
{
    /// <summary>
    /// Claims the run, or returns <see langword="null"/> when another host owns it or it is done. A run whose
    /// owner has not reported for two hours is taken over; one that did not succeed is retried after 15 minutes.
    /// </summary>
    Task<JobClaim?> TryClaimAsync(string job, string runKey, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Returns <see langword="false"/> when the run is no longer held by this claim.</summary>
    Task<bool> HeartbeatAsync(JobClaim claim, DateTimeOffset now, CancellationToken cancellationToken);

    Task FinishAsync(
        JobClaim claim,
        string outcome,
        string? detail,
        DateTimeOffset now,
        CancellationToken cancellationToken);

    Task<bool> IsFinishedAsync(string job, string runKey, CancellationToken cancellationToken);
}
