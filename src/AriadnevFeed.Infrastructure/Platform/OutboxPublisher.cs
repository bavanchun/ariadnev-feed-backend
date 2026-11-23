using System.Data;
using System.Diagnostics;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace AriadnevFeed.Infrastructure.Platform;

internal sealed partial class OutboxPublisher(
    IServiceScopeFactory scopes,
    ConnectionFactory broker,
    TimeProvider clock,
    IOptions<MessagingOptions> options,
    ILogger<OutboxPublisher> logger) : BackgroundService
{
    private const int MaxErrorLength = 500;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var metricsRegistration = MessagingTelemetry.RegisterOutboxMetrics(ReadOutboxMetrics);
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
                LogPublishFailure(logger, exception.GetType().Name);
                await Task.Delay(options.Value.ReconnectDelay, clock, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    private async Task RunSessionAsync(CancellationToken stoppingToken)
    {
        var connection = await broker.CreateConnectionAsync(stoppingToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var channel = await connection.CreateChannelAsync(
                new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true),
                stoppingToken).ConfigureAwait(false);
            await using (channel.ConfigureAwait(false))
            {
                await BrokerQueues.DeclareAsync(channel, options.Value.InboxRetryDelay, stoppingToken).ConfigureAwait(false);
                while (channel.IsOpen && !stoppingToken.IsCancellationRequested)
                {
                    if (!await PublishNextAsync(channel, stoppingToken).ConfigureAwait(false))
                    {
                        await Task.Delay(options.Value.OutboxPollInterval, clock, stoppingToken).ConfigureAwait(false);
                    }
                }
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
                var message = await SelectNextMessageAsync(database, cancellationToken).ConfigureAwait(false);
                if (message is null)
                {
                    return false;
                }

                var failure = await TryPublishMessageAsync(channel, message, cancellationToken).ConfigureAwait(false);
                if (failure is null)
                {
                    message.PublishedAt = clock.GetUtcNow();
                    await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                    return true;
                }

                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                await RecordPublishFailureAsync(message.Id, failure, cancellationToken).ConfigureAwait(false);
                if (IsChannelLoss(channel, failure))
                {
                    throw failure;
                }

                return true;
            }
        }
    }

    private async Task<OutboxMessage?> SelectNextMessageAsync(PlatformDbContext database, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var batch = await database.OutboxMessages
            .FromSqlInterpolated($"""
                SELECT id, event_name, payload, created_at, published_at, attempts, last_error, next_attempt_at, parked_at, trace_parent, trace_state
                FROM platform.outbox_messages
                WHERE published_at IS NULL AND parked_at IS NULL AND (next_attempt_at IS NULL OR next_attempt_at <= {now})
                ORDER BY created_at, id
                LIMIT 1
                FOR UPDATE SKIP LOCKED
                """)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return batch.Count == 0 ? null : batch[0];
    }

    private static async Task<Exception?> TryPublishMessageAsync(
        IChannel channel,
        OutboxMessage message,
        CancellationToken cancellationToken)
    {
        var parentContext = TraceContext.TryParse(message.TraceParent, message.TraceState, out var parsed)
            ? parsed
            : default;
        var headers = new Dictionary<string, object?>(StringComparer.Ordinal);
        using var activity = MessagingTelemetry.StartPublishActivity(message.Id, parentContext);
        TraceContext.Inject(activity, parentContext, headers);

        var properties = new BasicProperties
        {
            MessageId = message.Id.ToString("D"),
            Type = message.EventName,
            ContentType = "application/json",
            Persistent = true,
            Headers = headers,
        };

        try
        {
            await channel.BasicPublishAsync(string.Empty, BrokerQueues.Deliveries, mandatory: true,
                properties, Encoding.UTF8.GetBytes(message.Payload), cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            activity?.SetStatus(ActivityStatusCode.Error, exception.GetType().Name);
            MessagingTelemetry.OutboxPublishFailures.Add(1);
            return exception;
        }
    }

    private async Task RecordPublishFailureAsync(Guid messageId, Exception failure, CancellationToken cancellationToken)
    {
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var database = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
            var transaction = await database.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                var rows = await database.OutboxMessages
                    .FromSqlInterpolated($"""
                        SELECT id, event_name, payload, created_at, published_at, attempts, last_error, next_attempt_at, parked_at, trace_parent, trace_state
                        FROM platform.outbox_messages
                        WHERE id = {messageId}
                        FOR UPDATE
                        """)
                    .ToListAsync(cancellationToken).ConfigureAwait(false);
                var row = rows.Count == 0 ? null : rows[0];
                if (row is null || row.PublishedAt is not null || row.ParkedAt is not null)
                {
                    return;
                }

                var failedAt = clock.GetUtcNow();
                row.Attempts++;
                row.LastError = FormatLastError(failure);
                if (row.Attempts >= options.Value.OutboxMaxAttempts)
                {
                    row.ParkedAt = failedAt;
                    row.NextAttemptAt = null;
                    LogOutboxParked(logger, row.Id, row.EventName);
                }
                else
                {
                    row.NextAttemptAt = failedAt + CalculateBackoff(row.Attempts);
                }

                await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private TimeSpan CalculateBackoff(int attempts)
    {
        var settings = options.Value;
        var exponent = Math.Clamp(attempts, 1, 30);
        var delaySeconds = settings.OutboxBackoffBase.TotalSeconds * Math.Pow(2, exponent);
        var cappedSeconds = Math.Min(delaySeconds, settings.OutboxBackoffCap.TotalSeconds);
        return TimeSpan.FromSeconds(cappedSeconds);
    }

    private static bool IsChannelLoss(IChannel channel, Exception failure) =>
        !channel.IsOpen ||
        failure is AlreadyClosedException or OperationInterruptedException or BrokerUnreachableException or IOException;

    private static string FormatLastError(Exception failure)
    {
        var typeName = failure.GetType().Name;
        var message = failure.Message;
        var formatted = string.IsNullOrWhiteSpace(message) ? typeName : $"{typeName}: {message}";
        return formatted.Length <= MaxErrorLength ? formatted : formatted[..MaxErrorLength];
    }

    private MessagingTelemetry.OutboxMetricsSnapshot? ReadOutboxMetrics()
    {
        try
        {
            using var scope = scopes.CreateScope();
            var database = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
            var connection = database.Database.GetDbConnection();
            var shouldClose = connection.State != ConnectionState.Open;
            if (shouldClose)
            {
                connection.Open();
            }

            try
            {
                using var command = connection.CreateCommand();
                command.CommandTimeout = 5;
                command.CommandText = """
                    SELECT
                        (SELECT created_at FROM platform.outbox_messages
                         WHERE published_at IS NULL AND parked_at IS NULL
                         ORDER BY created_at, id
                         LIMIT 1) AS oldest_created_at,
                        (SELECT count(*) FROM platform.outbox_messages
                         WHERE parked_at IS NOT NULL) AS parked_count
                    """;
                using var reader = command.ExecuteReader();
                if (!reader.Read())
                {
                    return new MessagingTelemetry.OutboxMetricsSnapshot(0d, 0L);
                }

                var ageSeconds = reader.IsDBNull(0)
                    ? 0d
                    : Math.Max(0d, (clock.GetUtcNow() - reader.GetFieldValue<DateTimeOffset>(0)).TotalSeconds);
                var parkedCount = reader.GetInt64(1);
                return new MessagingTelemetry.OutboxMetricsSnapshot(ageSeconds, parkedCount);
            }
            finally
            {
                if (shouldClose)
                {
                    connection.Close();
                }
            }
        }
        catch (Exception exception)
        {
            LogMetricsQueryFailure(logger, exception.GetType().Name);
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Outbox publishing will retry after {FailureType}")]
    private static partial void LogPublishFailure(ILogger logger, string failureType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Outbox message {OutboxMessageId} for event {EventName} was parked after repeated delivery failures")]
    private static partial void LogOutboxParked(ILogger logger, Guid outboxMessageId, string eventName);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Outbox metrics collection failed after {FailureType}")]
    private static partial void LogMetricsQueryFailure(ILogger logger, string failureType);
}
