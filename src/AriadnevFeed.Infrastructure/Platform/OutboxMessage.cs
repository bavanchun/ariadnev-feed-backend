using Microsoft.EntityFrameworkCore;

namespace AriadnevFeed.Infrastructure.Platform;

internal sealed class OutboxMessage
{
    public required Guid Id { get; init; }
    public required string EventName { get; init; }
    public required string Payload { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? PublishedAt { get; set; }
}
