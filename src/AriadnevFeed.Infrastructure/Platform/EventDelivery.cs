using System.Text.Json;
using AriadnevFeed.Application.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace AriadnevFeed.Infrastructure.Platform;

internal sealed class EventDelivery<TEvent> : IEventDelivery where TEvent : IIntegrationEvent
{
    public string EventName => TEvent.Name;

    public Task HandleAsync(IServiceProvider services, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        var message = JsonSerializer.Deserialize<TEvent>(payload.Span)
            ?? throw new InvalidDataException("The event payload is empty.");
        return services.GetRequiredService<IIntegrationEventProcessor<TEvent>>().HandleAsync(message, cancellationToken);
    }
}
