using System.Text.Json;
using AriadnevFeed.Application.Platform;
using Microsoft.Extensions.DependencyInjection;

namespace AriadnevFeed.Infrastructure.Platform;

internal sealed class EventDelivery<TEvent> : IEventDelivery where TEvent : IIntegrationEvent
{
    public string EventName => TEvent.Name;

    public object Deserialize(ReadOnlyMemory<byte> payload) =>
        JsonSerializer.Deserialize<TEvent>(payload.Span)
            ?? throw new InvalidDataException("The event payload is empty.");

    public Task HandleAsync(IServiceProvider services, object integrationEvent, CancellationToken cancellationToken) =>
        services.GetRequiredService<IIntegrationEventProcessor<TEvent>>()
            .HandleAsync((TEvent)integrationEvent, cancellationToken);
}
