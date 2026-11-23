using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using AriadnevFeed.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace AriadnevFeed.Infrastructure.Platform;

internal sealed partial class InboxConsumer(
    IServiceScopeFactory scopes,
    ConnectionFactory broker,
    IEnumerable<IEventDelivery> deliveries,
    TimeProvider clock,
    IOptions<MessagingOptions> options,
    ILogger<InboxConsumer> logger) : BackgroundService
{
    private const string DeliveryAttemptHeader = "x-delivery-attempt";
    private const string DeathHeader = "x-death";
    private const string DeathQueueKey = "queue";

    private readonly Dictionary<string, IEventDelivery> _handlers = deliveries.ToDictionary(
        delivery => delivery.EventName, StringComparer.Ordinal);

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var connection = await broker.CreateConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using (connection.ConfigureAwait(false))
            {
                var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                await using (channel.ConfigureAwait(false))
                {
                    await BrokerQueues.DeclareAsync(channel, options.Value.InboxRetryDelay, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            LogConsumerFailure(logger, exception.GetType().Name);
        }

        await base.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunSessionAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                LogConsumerFailure(logger, exception.GetType().Name);
                await Task.Delay(options.Value.ReconnectDelay, clock, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    private async Task RunSessionAsync(CancellationToken stoppingToken)
    {
        var connection = await broker.CreateConnectionAsync(stoppingToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var channel = await connection.CreateChannelAsync(cancellationToken: stoppingToken).ConfigureAwait(false);
            await using (channel.ConfigureAwait(false))
            {
                var retryChannel = await connection.CreateChannelAsync(
                    new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true),
                    stoppingToken).ConfigureAwait(false);
                await using (retryChannel.ConfigureAwait(false))
                {
                    await BrokerQueues.DeclareAsync(channel, options.Value.InboxRetryDelay, stoppingToken).ConfigureAwait(false);
                    await channel.BasicQosAsync(0, 1, global: false, stoppingToken).ConfigureAwait(false);
                    var consumer = new AsyncEventingBasicConsumer(channel);
                    consumer.ReceivedAsync += (_, delivery) => ReceiveAsync(channel, retryChannel, delivery, stoppingToken);
                    await channel.BasicConsumeAsync(BrokerQueues.Deliveries, autoAck: false, consumer, stoppingToken).ConfigureAwait(false);

                    while (channel.IsOpen && retryChannel.IsOpen && !stoppingToken.IsCancellationRequested)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(1), clock, stoppingToken).ConfigureAwait(false);
                    }
                }
            }
        }
    }

    private async Task ReceiveAsync(
        IChannel channel,
        IChannel retryChannel,
        BasicDeliverEventArgs delivery,
        CancellationToken stoppingToken)
    {
        if (!TryDecodeDelivery(delivery, out var id, out var handler, out var integrationEvent, out var poisonFailure))
        {
            await DeadLetterAsync(channel, delivery.DeliveryTag, poisonFailure!, stoppingToken).ConfigureAwait(false);
            return;
        }

        var parentContext = TraceContext.Extract(delivery.BasicProperties.Headers);
        using var processActivity = MessagingTelemetry.StartProcessActivity(id, parentContext);

        try
        {
            await ProcessInTransactionAsync(id, handler!, integrationEvent!, stoppingToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            processActivity?.SetStatus(ActivityStatusCode.Error, exception.GetType().Name);
            await HandleRetryableFailureAsync(channel, retryChannel, delivery, exception, stoppingToken).ConfigureAwait(false);
            return;
        }

        await AcknowledgeAsync(channel, delivery.DeliveryTag, stoppingToken).ConfigureAwait(false);
    }

    private bool TryDecodeDelivery(
        BasicDeliverEventArgs delivery,
        out Guid id,
        out IEventDelivery? handler,
        out object? integrationEvent,
        out string? failureType)
    {
        handler = null;
        integrationEvent = null;
        failureType = null;

        if (!Guid.TryParseExact(delivery.BasicProperties.MessageId, "D", out id) ||
            delivery.BasicProperties.Type is not { } name ||
            !_handlers.TryGetValue(name, out handler))
        {
            failureType = nameof(InvalidDataException);
            return false;
        }

        try
        {
            integrationEvent = handler.Deserialize(delivery.Body);
            return true;
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException)
        {
            failureType = exception.GetType().Name;
            return false;
        }
    }

    private async Task ProcessInTransactionAsync(
        Guid id,
        IEventDelivery handler,
        object integrationEvent,
        CancellationToken stoppingToken)
    {
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var services = scope.ServiceProvider;
            var database = services.GetRequiredService<PlatformDbContext>();
            var unitOfWork = services.GetRequiredService<UnitOfWork>();
            await unitOfWork.ExecuteAsync(async token =>
            {
                var inserted = await database.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                     INSERT INTO platform.inbox_messages (id, processed_at) VALUES ({id}, {clock.GetUtcNow()})
                     ON CONFLICT (id) DO NOTHING
                     """, token).ConfigureAwait(false);
                if (inserted > 0)
                {
                    await handler.HandleAsync(services, integrationEvent, token).ConfigureAwait(false);
                }
            }, stoppingToken).ConfigureAwait(false);
        }
    }

    private async Task HandleRetryableFailureAsync(
        IChannel channel,
        IChannel retryChannel,
        BasicDeliverEventArgs delivery,
        Exception exception,
        CancellationToken stoppingToken)
    {
        var nextAttempt = ReadDeliveryAttempt(delivery.BasicProperties.Headers) + 1;
        if (nextAttempt >= options.Value.InboxMaxDeliveryAttempts)
        {
            await DeadLetterAsync(channel, delivery.DeliveryTag, exception.GetType().Name, stoppingToken).ConfigureAwait(false);
            return;
        }

        var retryProperties = BuildRetryProperties(delivery.BasicProperties, nextAttempt);
        try
        {
            await retryChannel.BasicPublishAsync(string.Empty, BrokerQueues.Retries, mandatory: true,
                retryProperties, delivery.Body, stoppingToken).ConfigureAwait(false);
        }
        catch (Exception publishException) when (!stoppingToken.IsCancellationRequested)
        {
            LogRetryPublishFailure(logger, publishException.GetType().Name);
            await DelayBeforeRequeueAsync(channel, delivery.DeliveryTag, stoppingToken).ConfigureAwait(false);
            return;
        }

        MessagingTelemetry.InboxRetries.Add(1);
        LogRetryDelivery(logger, exception.GetType().Name, nextAttempt);
        await AcknowledgeAsync(channel, delivery.DeliveryTag, stoppingToken).ConfigureAwait(false);
    }

    private async Task DelayBeforeRequeueAsync(IChannel channel, ulong deliveryTag, CancellationToken stoppingToken)
    {
        if (!channel.IsOpen)
        {
            return;
        }

        await Task.Delay(options.Value.ReconnectDelay, clock, stoppingToken).ConfigureAwait(false);
        if (channel.IsOpen)
        {
            await channel.BasicNackAsync(deliveryTag, multiple: false, requeue: true, stoppingToken).ConfigureAwait(false);
        }
    }

    private async Task AcknowledgeAsync(IChannel channel, ulong deliveryTag, CancellationToken stoppingToken)
    {
        try
        {
            await channel.BasicAckAsync(deliveryTag, multiple: false, stoppingToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            LogAckFailure(logger, exception.GetType().Name);
            await CloseChannelQuietlyAsync(channel).ConfigureAwait(false);
        }
    }

    private static async Task CloseChannelQuietlyAsync(IChannel channel)
    {
        if (!channel.IsOpen)
        {
            return;
        }

        try
        {
            await channel.AbortAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is AlreadyClosedException or OperationInterruptedException or IOException or ObjectDisposedException)
        {
            // Session loop will reconnect once the consume channel is closed.
        }
    }

    private async Task DeadLetterAsync(IChannel channel, ulong deliveryTag, string failureType, CancellationToken stoppingToken)
    {
        LogRejectedDelivery(logger, failureType);
        MessagingTelemetry.InboxDeadLettered.Add(1);
        await channel.BasicNackAsync(deliveryTag, multiple: false, requeue: false, stoppingToken).ConfigureAwait(false);
    }

    private static BasicProperties BuildRetryProperties(IReadOnlyBasicProperties original, int nextAttempt)
    {
        var headers = TraceContext.CopyApplicationAndTraceHeaders(original.Headers);
        headers[DeliveryAttemptHeader] = nextAttempt;

        return new BasicProperties
        {
            MessageId = original.MessageId,
            Type = original.Type,
            ContentType = original.ContentType,
            ContentEncoding = original.ContentEncoding,
            CorrelationId = original.CorrelationId,
            ReplyTo = original.ReplyTo,
            AppId = original.AppId,
            Timestamp = original.Timestamp,
            Persistent = true,
            Headers = headers,
        };
    }

    private static int ReadDeliveryAttempt(IDictionary<string, object?>? headers)
    {
        if (headers is null || IsDeadLetterReplay(headers) || !headers.TryGetValue(DeliveryAttemptHeader, out var raw) || raw is null)
        {
            return 0;
        }

        return raw switch
        {
            int value => value,
            long value => checked((int)value),
            short value => value,
            sbyte value => value,
            byte value => value,
            uint value => checked((int)value),
            ulong value => checked((int)value),
            byte[] bytes when int.TryParse(Encoding.UTF8.GetString(bytes), CultureInfo.InvariantCulture, out var parsed) => parsed,
            string text when int.TryParse(text, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => 0,
        };
    }

    private static bool IsDeadLetterReplay(IDictionary<string, object?> headers)
    {
        if (!headers.TryGetValue(DeathHeader, out var rawDeath) || rawDeath is not IEnumerable entries)
        {
            return false;
        }

        foreach (var entry in entries)
        {
            var queueName = ReadDeathQueueName(entry);
            if (string.Equals(queueName, BrokerQueues.DeadLetters, StringComparison.Ordinal) ||
                string.Equals(queueName, BrokerQueues.Deliveries, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string? ReadDeathQueueName(object? entry)
    {
        var rawQueue = entry switch
        {
            IDictionary<string, object?> genericDictionary when genericDictionary.TryGetValue(DeathQueueKey, out var value) => value,
            IDictionary dictionary when dictionary.Contains(DeathQueueKey) => dictionary[DeathQueueKey],
            _ => null,
        };

        return rawQueue switch
        {
            string text => text,
            byte[] bytes => Encoding.UTF8.GetString(bytes),
            ReadOnlyMemory<byte> memory => Encoding.UTF8.GetString(memory.Span),
            _ => null,
        };
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Inbox consumer will reconnect after {FailureType}")]
    private static partial void LogConsumerFailure(ILogger logger, string failureType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Event delivery was rejected after {FailureType}")]
    private static partial void LogRejectedDelivery(ILogger logger, string failureType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Event delivery will retry after {FailureType} on attempt {Attempt}")]
    private static partial void LogRetryDelivery(ILogger logger, string failureType, int attempt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Event retry republish failed after {FailureType}")]
    private static partial void LogRetryPublishFailure(ILogger logger, string failureType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Event delivery acknowledgement failed after {FailureType}")]
    private static partial void LogAckFailure(ILogger logger, string failureType);
}
