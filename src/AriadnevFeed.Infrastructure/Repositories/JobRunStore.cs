using AriadnevFeed.Application.Repositories;
using Npgsql;

namespace AriadnevFeed.Infrastructure.Repositories;

/// <summary>
/// Claims are single statements on their own connections, so they are visible to other hosts at once and do
/// not depend on the unit of work doing the job's writes.
/// </summary>
internal sealed class JobRunStore(NpgsqlDataSource dataSource) : IJobRunStore
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromHours(2);
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(15);

    public async Task<JobClaim?> TryClaimAsync(
        string job,
        string runKey,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var startedAt = now.ToUniversalTime();
        var command = dataSource.CreateCommand(
            """
            INSERT INTO repositories.job_runs AS run (id, job, run_key, started_at, heartbeat_at)
            VALUES (@id, @job, @runKey, @now, @now)
            ON CONFLICT (job, run_key) DO UPDATE
            SET started_at = @now, heartbeat_at = @now, finished_at = NULL, outcome = NULL, detail = NULL
            WHERE (run.finished_at IS NULL AND run.heartbeat_at < @staleBefore)
               OR run.outcome = @interrupted
               OR (run.outcome IN (@incomplete, @failed) AND run.finished_at <= @retryBefore)
            RETURNING id
            """);
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.AddWithValue("id", Guid.CreateVersion7());
            command.Parameters.AddWithValue("job", job);
            command.Parameters.AddWithValue("runKey", runKey);
            command.Parameters.AddWithValue("now", startedAt);
            command.Parameters.AddWithValue("staleBefore", startedAt - StaleAfter);
            command.Parameters.AddWithValue("retryBefore", startedAt - RetryAfter);
            command.Parameters.AddWithValue("interrupted", JobOutcomes.Interrupted);
            command.Parameters.AddWithValue("incomplete", JobOutcomes.Incomplete);
            command.Parameters.AddWithValue("failed", JobOutcomes.Failed);
            return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is Guid id
                ? new JobClaim(id, startedAt)
                : null;
        }
    }

    public async Task<bool> HeartbeatAsync(JobClaim claim, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claim);
        var command = dataSource.CreateCommand(
            """
            UPDATE repositories.job_runs SET heartbeat_at = @now
            WHERE id = @id AND started_at = @startedAt AND finished_at IS NULL
            """);
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.AddWithValue("id", claim.Id);
            command.Parameters.AddWithValue("startedAt", claim.StartedAt);
            command.Parameters.AddWithValue("now", now.ToUniversalTime());
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
        }
    }

    public async Task FinishAsync(
        JobClaim claim,
        string outcome,
        string? detail,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claim);
        var command = dataSource.CreateCommand(
            """
            UPDATE repositories.job_runs
            SET finished_at = @now, heartbeat_at = @now, outcome = @outcome, detail = @detail
            WHERE id = @id AND started_at = @startedAt
            """);
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.AddWithValue("id", claim.Id);
            command.Parameters.AddWithValue("startedAt", claim.StartedAt);
            command.Parameters.AddWithValue("now", now.ToUniversalTime());
            command.Parameters.AddWithValue("outcome", outcome);
            command.Parameters.AddWithValue("detail", (object?)detail ?? DBNull.Value);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<bool> IsFinishedAsync(string job, string runKey, CancellationToken cancellationToken)
    {
        var command = dataSource.CreateCommand(
            """
            SELECT EXISTS (
                SELECT 1 FROM repositories.job_runs
                WHERE job = @job AND run_key = @runKey AND finished_at IS NOT NULL AND outcome <> @interrupted)
            """);
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.AddWithValue("job", job);
            command.Parameters.AddWithValue("runKey", runKey);
            command.Parameters.AddWithValue("interrupted", JobOutcomes.Interrupted);
            return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
        }
    }
}
