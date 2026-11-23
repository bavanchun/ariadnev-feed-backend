using System.Diagnostics.Metrics;
using System.Text;
using AriadnevFeed.Application;
using AriadnevFeed.Application.Platform;
using AriadnevFeed.Infrastructure.Platform;
using AriadnevFeed.Tests.Support;
using DotNet.Testcontainers.Builders;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.RabbitMq;
using Xunit;

namespace AriadnevFeed.Ingestion.IntegrationTests;

public sealed class OutboxDeliveryTests(PlatformContainers platform) : IClassFixture<PlatformContainers>
{
    [Fact]
    public void MessagingOptionsProductionDefaultsMatchDeliveryPolicy()
    {
        var defaults = new MessagingOptions();
        Assert.Equal(TimeSpan.FromSeconds(1), defaults.OutboxBackoffBase);
        Assert.Equal(TimeSpan.FromMinutes(5), defaults.OutboxBackoffCap);
        Assert.Equal(10, defaults.OutboxMaxAttempts);
        Assert.Equal(TimeSpan.FromSeconds(30), defaults.InboxRetryDelay);
        Assert.Equal(5, defaults.InboxMaxDeliveryAttempts);
    }

    [Fact]
    public async Task OversizedOutboxRowParksAfterTenAttemptsWhileFollowingRowsPublish()
    {
        using var timeLimit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeLimit.CancelAfter(TimeSpan.FromSeconds(60));
        var token = timeLimit.Token;

        await using var constrainedBroker = BuildConstrainedBroker();
        await constrainedBroker.StartAsync(token);

        await using var source = NpgsqlDataSource.Create(platform.Postgres);
        await ResetStateAsync(source, token);

        var metrics = new OutboxMetricsProbe();
        using var meterListener = CreateMetricsListener(metrics);

        await using var host = BuildHost(constrainedBroker.GetConnectionString());
        var poisonId = Guid.CreateVersion7();
        var normalId = Guid.CreateVersion7();
        await EnqueuePairAsync(host.Services, poisonId, normalId, token);

        await host.StartAsync(token);

        await UntilAsync(async () =>
            await ReadDeliveriesAsync(source, normalId, token).ConfigureAwait(false) == 1 &&
            await CountAsync(source, "SELECT count(*) FROM platform.outbox_messages WHERE parked_at IS NOT NULL", token).ConfigureAwait(false) == 1,
            token);

        await AssertParkedRowAsync(source, token);
        Assert.Equal(1, await ReadDeliveriesAsync(source, normalId, token));
        Assert.Equal(0, await ReadDeliveriesAsync(source, poisonId, token));
        Assert.Equal(10L, metrics.PublishFailures);

        meterListener.RecordObservableInstruments();
        Assert.Equal(1L, metrics.ParkedCount);
        Assert.Equal(0d, metrics.OldestUnpublishedAge);

        await host.StopAsync(token);
    }

    private static RabbitMqContainer BuildConstrainedBroker() =>
        new RabbitMqBuilder("rabbitmq:4.3.7-management")
            .WithPassword(Guid.NewGuid().ToString("N"))
            .WithResourceMapping(
                Encoding.UTF8.GetBytes("max_message_size = 4096\n"),
                FilePath.Of("/etc/rabbitmq/conf.d/99-max-message-size.conf"))
            .Build();

    private WebApplication BuildHost(string brokerConnectionString)
    {
        var settings = new Dictionary<string, string?>(platform.ConnectionSettings, StringComparer.Ordinal)
        {
            ["ConnectionStrings:broker"] = brokerConnectionString,
        };

        return IngestionHost.Build([], app =>
        {
            app.Configuration.AddInMemoryCollection(settings);
            app.WebHost.UseUrls("http://127.0.0.1:0");
            Feed.TestHostExtensions.DisableBackgroundPolling(app.Services);
            app.Services.Configure<MessagingOptions>(options =>
            {
                options.OutboxBackoffBase = TimeSpan.FromMilliseconds(20);
                options.OutboxBackoffCap = TimeSpan.FromMilliseconds(80);
                options.OutboxPollInterval = TimeSpan.FromMilliseconds(25);
                options.ReconnectDelay = TimeSpan.FromMilliseconds(25);
                options.InboxRetryDelay = TimeSpan.FromMilliseconds(200);
            });
            app.Services.AddCommand<EnqueuePayload, EnqueuePayloadHandler>();
            app.Services.AddIntegrationEvent<PayloadEvent, PayloadEventProcessor>();
        });
    }

    private static async Task ResetStateAsync(NpgsqlDataSource source, CancellationToken token)
    {
        var setup = source.CreateCommand("""
            CREATE TABLE IF NOT EXISTS platform.outbox_test_state (id uuid PRIMARY KEY, deliveries integer NOT NULL DEFAULT 0);
            TRUNCATE TABLE platform.outbox_test_state, platform.outbox_messages, platform.inbox_messages;
            """);
        await using (setup.ConfigureAwait(false))
        {
            await setup.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
    }

    private static async Task EnqueuePairAsync(IServiceProvider services, Guid poisonId, Guid normalId, CancellationToken token)
    {
        var oversizedBody = "OVERSIZED_BODY_MARKER_" + new string('x', 8192);
        var scope = services.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var dispatcher = scope.ServiceProvider.GetRequiredService<Dispatcher>();
            await dispatcher.SendAsync(new EnqueuePayload(poisonId, oversizedBody), token).ConfigureAwait(false);
            await dispatcher.SendAsync(new EnqueuePayload(normalId, "normal-body"), token).ConfigureAwait(false);
        }
    }

    private static async Task AssertParkedRowAsync(NpgsqlDataSource source, CancellationToken token)
    {
        var readPoison = source.CreateCommand("""
            SELECT attempts, last_error, published_at, parked_at
            FROM platform.outbox_messages
            WHERE parked_at IS NOT NULL
            """);
        await using (readPoison.ConfigureAwait(false))
        {
            var reader = await readPoison.ExecuteReaderAsync(token).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                Assert.True(await reader.ReadAsync(token).ConfigureAwait(false));
                Assert.Equal(10, reader.GetInt32(0));
                var lastError = reader.GetString(1);
                Assert.False(string.IsNullOrWhiteSpace(lastError));
                Assert.True(lastError.Length <= 500);
                Assert.DoesNotContain("OVERSIZED_BODY_MARKER_", lastError, StringComparison.Ordinal);
                Assert.True(reader.IsDBNull(2));
                Assert.False(reader.IsDBNull(3));
            }
        }
    }

    private static MeterListener CreateMetricsListener(OutboxMetricsProbe probe)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, activeListener) =>
            {
                if (string.Equals(instrument.Meter.Name, "AriadnevFeed.Platform.Messaging", StringComparison.Ordinal))
                {
                    activeListener.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, _, _) => probe.RecordLong(instrument.Name, measurement));
        listener.SetMeasurementEventCallback<double>((instrument, measurement, _, _) => probe.RecordDouble(instrument.Name, measurement));
        listener.Start();
        return listener;
    }

    private static async Task<long> CountAsync(NpgsqlDataSource source, string sql, CancellationToken token)
    {
        var command = source.CreateCommand(sql);
        await using (command.ConfigureAwait(false))
        {
            return Assert.IsType<long>(await command.ExecuteScalarAsync(token).ConfigureAwait(false));
        }
    }

    private static async Task<int> ReadDeliveriesAsync(NpgsqlDataSource source, Guid id, CancellationToken token)
    {
        var command = source.CreateCommand("SELECT deliveries FROM platform.outbox_test_state WHERE id = @id");
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.AddWithValue("id", id);
            return Assert.IsType<int>(await command.ExecuteScalarAsync(token).ConfigureAwait(false));
        }
    }

    private static async Task UntilAsync(Func<Task<bool>> condition, CancellationToken token)
    {
        while (!await condition().ConfigureAwait(false))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), token).ConfigureAwait(false);
        }
    }

    private sealed class OutboxMetricsProbe
    {
        private long _publishFailures;
        private long _parkedCount = -1;
        private double _oldestUnpublishedAge = -1;

        public long PublishFailures => Volatile.Read(ref _publishFailures);
        public long ParkedCount => Volatile.Read(ref _parkedCount);
        public double OldestUnpublishedAge => Volatile.Read(ref _oldestUnpublishedAge);

        public void RecordLong(string name, long value)
        {
            if (string.Equals(name, "ariadnevfeed.outbox.publish_failures", StringComparison.Ordinal))
            {
                Interlocked.Add(ref _publishFailures, value);
            }
            else if (string.Equals(name, "ariadnevfeed.outbox.parked", StringComparison.Ordinal))
            {
                Volatile.Write(ref _parkedCount, value);
            }
        }

        public void RecordDouble(string name, double value)
        {
            if (string.Equals(name, "ariadnevfeed.outbox.oldest_unpublished_age", StringComparison.Ordinal))
            {
                Volatile.Write(ref _oldestUnpublishedAge, value);
            }
        }
    }

    private sealed record EnqueuePayload(Guid Id, string Body) : ICommand;

    private sealed record PayloadEvent(Guid Id, string Body) : IIntegrationEvent
    {
        public static string Name => "test.payload-event";
    }

    private sealed class EnqueuePayloadHandler(PlatformDbContext database, IOutbox outbox) : ICommandHandler<EnqueuePayload>
    {
        public async Task HandleAsync(EnqueuePayload command, CancellationToken cancellationToken)
        {
            await database.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO platform.outbox_test_state (id) VALUES ({command.Id})", cancellationToken).ConfigureAwait(false);
            outbox.Enqueue(new PayloadEvent(command.Id, command.Body));
        }
    }

    private sealed class PayloadEventProcessor(PlatformDbContext database) : IIntegrationEventProcessor<PayloadEvent>
    {
        public async Task HandleAsync(PayloadEvent integrationEvent, CancellationToken cancellationToken)
        {
            var updated = await database.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE platform.outbox_test_state SET deliveries = deliveries + 1 WHERE id = {integrationEvent.Id}",
                cancellationToken).ConfigureAwait(false);
            Assert.Equal(1, updated);
        }
    }
}
