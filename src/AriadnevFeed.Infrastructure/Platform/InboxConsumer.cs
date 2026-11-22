using System.Text.Json;
using AriadnevFeed.Application.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace AriadnevFeed.Infrastructure.Platform;

internal sealed partial class InboxConsumer(
    IServiceScopeFactory scopes,
    ConnectionFactory broker,
    IEnumerable<IEventDelivery> deliveries,
    TimeProvider clock,
    ILogger<InboxConsumer> logger) : BackgroundService
{
    private readonly Dictionary<string, IEventDelivery> _handlers = deliveries.ToDictionary(
        delivery => delivery.EventName, StringComparer.Ordinal);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var connection = await broker.CreateConnectionAsync(stoppingToken).ConfigureAwait(false);
                await using (connection.ConfigureAwait(false))
                {
                    var channel = await connection.CreateChannelAsync(cancellationToken: stoppingToken).ConfigureAwait(false);
                    await using (channel.ConfigureAwait(false))
                    {
                        await BrokerQueues.DeclareAsync(channel, stoppingToken).ConfigureAwait(false);
                        await channel.BasicQosAsync(0, 1, global: false, stoppingToken).ConfigureAwait(false);
                        var consumer = new AsyncEventingBasicConsumer(channel);
                        consumer.ReceivedAsync += (_, delivery) => ReceiveAsync(channel, delivery, stoppingToken);
                        await channel.BasicConsumeAsync(BrokerQueues.Deliveries, autoAck: false, consumer, stoppingToken).ConfigureAwait(false);

                        while (channel.IsOpen && !stoppingToken.IsCancellationRequested)
                        {
                            await Task.Delay(TimeSpan.FromSeconds(1), clock, stoppingToken).ConfigureAwait(false);
                        }
                    }
                }
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                LogConsumerFailure(logger, exception.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(2), clock, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    private async Task ReceiveAsync(IChannel channel, BasicDeliverEventArgs delivery, CancellationToken stoppingToken)
    {
        try
        {
            if (!Guid.TryParseExact(delivery.BasicProperties.MessageId, "D", out var id) ||
                delivery.BasicProperties.Type is not { } name || !_handlers.TryGetValue(name, out var handler))
            {
                throw new InvalidDataException("The event envelope has an unrecognised identifier or type.");
            }

            var scope = scopes.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var services = scope.ServiceProvider;
                var database = services.GetRequiredService<PlatformDbContext>();
                var transaction = await database.Database.BeginTransactionAsync(stoppingToken).ConfigureAwait(false);
                await using (transaction.ConfigureAwait(false))
                {
                    var inserted = await database.Database.ExecuteSqlInterpolatedAsync(
                $"""
                 INSERT INTO platform.inbox_messages (id, processed_at) VALUES ({id}, {clock.GetUtcNow()})
                 ON CONFLICT (id) DO NOTHING
                 """, stoppingToken).ConfigureAwait(false);
                    if (inserted > 0)
                    {
                        await handler.HandleAsync(services, delivery.Body, stoppingToken).ConfigureAwait(false);
                        await database.SaveChangesAsync(stoppingToken).ConfigureAwait(false);
                    }

                    await transaction.CommitAsync(stoppingToken).ConfigureAwait(false);
                }
            }
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            LogRejectedDelivery(logger, exception.GetType().Name);
            await channel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: false, stoppingToken).ConfigureAwait(false);
            return;
        }

        await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, stoppingToken).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Inbox consumer will reconnect after {FailureType}")]
    private static partial void LogConsumerFailure(ILogger logger, string failureType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Event delivery was rejected after {FailureType}")]
    private static partial void LogRejectedDelivery(ILogger logger, string failureType);
}
