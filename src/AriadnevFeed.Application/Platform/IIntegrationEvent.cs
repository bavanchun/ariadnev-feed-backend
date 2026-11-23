namespace AriadnevFeed.Application.Platform;

public interface IIntegrationEvent
{
    static abstract string Name { get; }
}
