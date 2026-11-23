namespace AriadnevFeed.Infrastructure.Platform;

internal sealed class OutboxMessage
{
    public required Guid Id { get; init; }
    public required string EventName { get; init; }
    public required string Payload { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? PublishedAt { get; set; }
    public int Attempts { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset? NextAttemptAt { get; set; }
    public DateTimeOffset? ParkedAt { get; set; }
    public string? TraceParent { get; init; }
    public string? TraceState { get; init; }
}
