namespace AriadnevFeed.Application.Platform;

public interface IOutbox
{
    void Enqueue<TEvent>(TEvent integrationEvent) where TEvent : IIntegrationEvent;
}
