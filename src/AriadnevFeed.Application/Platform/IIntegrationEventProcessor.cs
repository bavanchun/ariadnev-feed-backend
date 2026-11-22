namespace AriadnevFeed.Application.Platform;

public interface IIntegrationEventProcessor<in TEvent> where TEvent : IIntegrationEvent
{
    Task HandleAsync(TEvent integrationEvent, CancellationToken cancellationToken);
}
