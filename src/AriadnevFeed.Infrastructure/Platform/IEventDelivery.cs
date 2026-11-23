namespace AriadnevFeed.Infrastructure.Platform;

internal interface IEventDelivery
{
    string EventName { get; }
    object Deserialize(ReadOnlyMemory<byte> payload);
    Task HandleAsync(IServiceProvider services, object integrationEvent, CancellationToken cancellationToken);
}
