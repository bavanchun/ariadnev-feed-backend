using System.Text.Json;
using AriadnevFeed.Application.Platform;
using AriadnevFeed.Domain.Platform;
using AriadnevFeed.Infrastructure.Persistence;

namespace AriadnevFeed.Infrastructure.Platform;

internal sealed class Outbox(PlatformDbContext database, UnitOfWork unitOfWork, TimeProvider clock) : IOutbox
{
    public void Enqueue<TEvent>(TEvent integrationEvent) where TEvent : IIntegrationEvent
    {
        if (!unitOfWork.HasActiveTransaction)
        {
            throw new InvalidOperationException("An integration event must be enqueued inside an active unit of work.");
        }

        var createdAt = clock.GetUtcNow();
        var (traceParent, traceState) = TraceContext.CaptureCurrent();
        database.OutboxMessages.Add(new OutboxMessage
        {
            Id = MessageId.Create(createdAt),
            EventName = TEvent.Name,
            Payload = JsonSerializer.Serialize(integrationEvent),
            CreatedAt = createdAt,
            TraceParent = traceParent,
            TraceState = traceState,
        });
    }
}
