using System.Text.Json;
using AriadnevFeed.Application;
using AriadnevFeed.Application.Platform;
using AriadnevFeed.Domain.Platform;
using Microsoft.EntityFrameworkCore;

namespace AriadnevFeed.Infrastructure.Platform;

internal sealed class Outbox(PlatformDbContext database, TimeProvider clock) : IOutbox
{
    public void Enqueue<TEvent>(TEvent integrationEvent) where TEvent : IIntegrationEvent
    {
        if (database.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("An integration event must be enqueued inside a database transaction.");
        }

        var createdAt = clock.GetUtcNow();
        database.OutboxMessages.Add(new OutboxMessage
        {
            Id = MessageId.Create(createdAt),
            EventName = TEvent.Name,
            Payload = JsonSerializer.Serialize(integrationEvent),
            CreatedAt = createdAt,
        });
    }
}
