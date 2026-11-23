using Microsoft.EntityFrameworkCore;

namespace AriadnevFeed.Infrastructure.Platform;

internal sealed class InboxMessage
{
    public Guid Id { get; init; }
    public DateTimeOffset ProcessedAt { get; init; }
}
