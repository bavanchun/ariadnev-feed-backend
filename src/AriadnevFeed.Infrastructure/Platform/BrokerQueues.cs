using RabbitMQ.Client;

namespace AriadnevFeed.Infrastructure.Platform;

internal static class BrokerQueues
{
    public const string Deliveries = "platform.events";
    private const string DeadLetters = "platform.events.dead";

    public static async Task DeclareAsync(IChannel channel, CancellationToken cancellationToken)
    {
        await channel.QueueDeclareAsync(DeadLetters, durable: true, exclusive: false, autoDelete: false,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        await channel.QueueDeclareAsync(Deliveries, durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["x-dead-letter-exchange"] = string.Empty,
                ["x-dead-letter-routing-key"] = DeadLetters,
            }, cancellationToken: cancellationToken).ConfigureAwait(false);
    }
}
