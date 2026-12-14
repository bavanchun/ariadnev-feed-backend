namespace AriadnevFeed.Infrastructure.Repositories;

/// <summary>A claim on one run of a scheduled job, so that a second host instance does not repeat it.</summary>
internal sealed class JobRunRecord
{
    public Guid Id { get; set; }
    public string Job { get; set; } = string.Empty;
    public string RunKey { get; set; } = string.Empty;
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset HeartbeatAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public string? Outcome { get; set; }
    public string? Detail { get; set; }
}
