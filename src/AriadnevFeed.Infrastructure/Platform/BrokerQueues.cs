using RabbitMQ.Client;

namespace AriadnevFeed.Infrastructure.Platform;

internal static class BrokerQueues
{
    public const string Deliveries = "platform.events";
    public const string Retries = "platform.events.retry";
    public const string DeadLetters = "platform.events.dead";

    public static async Task DeclareAsync(IChannel channel, TimeSpan retryDelay, CancellationToken cancellationToken)
    {
        var retryTtlMilliseconds = Math.Max(1, checked((int)retryDelay.TotalMilliseconds));

        await channel.QueueDeclareAsync(DeadLetters, durable: true, exclusive: false, autoDelete: false,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        await channel.QueueDeclareAsync(Deliveries, durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["x-dead-letter-exchange"] = string.Empty,
                ["x-dead-letter-routing-key"] = DeadLetters,
            }, cancellationToken: cancellationToken).ConfigureAwait(false);
        await channel.QueueDeclareAsync(Retries, durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["x-message-ttl"] = retryTtlMilliseconds,
                ["x-dead-letter-exchange"] = string.Empty,
                ["x-dead-letter-routing-key"] = Deliveries,
            }, cancellationToken: cancellationToken).ConfigureAwait(false);
    }
}
