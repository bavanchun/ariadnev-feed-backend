using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;

namespace AriadnevFeed.Infrastructure.Platform;

internal sealed partial class OutboxPublisher(
    IServiceScopeFactory scopes,
    ConnectionFactory broker,
    TimeProvider clock,
    ILogger<OutboxPublisher> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var connection = await broker.CreateConnectionAsync(stoppingToken).ConfigureAwait(false);
                await using (connection.ConfigureAwait(false))
                {
                    var channel = await connection.CreateChannelAsync(
                    new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true),
                    stoppingToken).ConfigureAwait(false);
                    await using (channel.ConfigureAwait(false))
                    {
                        await BrokerQueues.DeclareAsync(channel, stoppingToken).ConfigureAwait(false);

                        while (channel.IsOpen && !stoppingToken.IsCancellationRequested)
                        {
                            if (!await PublishNextAsync(channel, stoppingToken).ConfigureAwait(false))
                            {
                                await Task.Delay(TimeSpan.FromMilliseconds(250), clock, stoppingToken).ConfigureAwait(false);
                            }
                        }
                    }
                }
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                LogPublishFailure(logger, exception.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(2), clock, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> PublishNextAsync(IChannel channel, CancellationToken cancellationToken)
    {
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var database = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
            var transaction = await database.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                var batch = await database.OutboxMessages
            .FromSqlRaw("""
                SELECT id, event_name, payload, created_at, published_at FROM platform.outbox_messages
                WHERE published_at IS NULL ORDER BY created_at, id LIMIT 1 FOR UPDATE SKIP LOCKED
                """)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
                if (batch.Count == 0)
                {
                    return false;
                }

                var message = batch[0];
                var properties = new BasicProperties
                {
                    MessageId = message.Id.ToString("D"),
                    Type = message.EventName,
                    ContentType = "application/json",
                    Persistent = true,
                };
                await channel.BasicPublishAsync(string.Empty, BrokerQueues.Deliveries, mandatory: true,
                    properties, Encoding.UTF8.GetBytes(message.Payload), cancellationToken).ConfigureAwait(false);
                message.PublishedAt = clock.GetUtcNow();
                await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return true;
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Outbox publishing will retry after {FailureType}")]
    private static partial void LogPublishFailure(ILogger logger, string failureType);
}
