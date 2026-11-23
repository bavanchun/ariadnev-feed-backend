using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AriadnevFeed.Application;
using AriadnevFeed.Application.Platform;
using AriadnevFeed.Infrastructure.Platform;
using AriadnevFeed.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using RabbitMQ.Client;
using Testcontainers.RabbitMq;
using Xunit;

namespace AriadnevFeed.Ingestion.IntegrationTests;

public sealed class InboxDeliveryTests(PlatformContainers platform) : IClassFixture<PlatformContainers>
{
    private static readonly TimeSpan TestRetryDelay = TimeSpan.FromMilliseconds(200);

    [Fact]
    public async Task TransientFailureRetriesThroughRetryQueueAndCommitsEffectOnce()
    {
        using var timeLimit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeLimit.CancelAfter(TimeSpan.FromSeconds(45));
        var token = timeLimit.Token;

        await using var source = NpgsqlDataSource.Create(platform.Postgres);
        await ResetStateAsync(source, token);

        var attempts = new AttemptTracker(failCount: 1);
        long retryCounter = 0;
        long deadLetterCounter = 0;
        using var meterListener = CreateCounterListener(
            onRetry: delta => Interlocked.Add(ref retryCounter, delta),
            onDeadLetter: delta => Interlocked.Add(ref deadLetterCounter, delta));

        await using var host = BuildHost(services =>
        {
            services.AddSingleton(attempts);
            services.AddCommand<EnqueueEvent, EnqueueEventHandler>();
            services.AddIntegrationEvent<DeliverySampleEvent, FlakySampleProcessor>();
        });
        await host.StartAsync(token);

        var itemId = Guid.CreateVersion7();
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var dispatcher = scope.ServiceProvider.GetRequiredService<Dispatcher>();
            await dispatcher.SendAsync(new EnqueueEvent(itemId), token);
        }

        await UntilAsync(async () =>
            await CountAsync(source, "SELECT count(*) FROM platform.inbox_messages", token).ConfigureAwait(false) == 1 &&
            await ReadDeliveriesAsync(source, itemId, token).ConfigureAwait(false) == 1, token);

        Assert.Equal(2, attempts.Calls);
        Assert.Equal(1L, Volatile.Read(ref retryCounter));
        Assert.Equal(0L, Volatile.Read(ref deadLetterCounter));

        await using var broker = await new ConnectionFactory { Uri = platform.Broker }.CreateConnectionAsync(token);
        await using var channel = await broker.CreateChannelAsync(cancellationToken: token);
        Assert.Equal(0u, await channel.MessageCountAsync("platform.events.dead", token));
        await host.StopAsync(token);
    }

    [Fact]
    public async Task PersistentTransientFailureDeadLettersAfterFiveDeliveries()
    {
        using var timeLimit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeLimit.CancelAfter(TimeSpan.FromSeconds(45));
        var token = timeLimit.Token;

        await using var source = NpgsqlDataSource.Create(platform.Postgres);
        await ResetStateAsync(source, token);

        var attempts = new AttemptTracker(failCount: int.MaxValue);
        long retryCounter = 0;
        long deadLetterCounter = 0;
        using var meterListener = CreateCounterListener(
            onRetry: delta => Interlocked.Add(ref retryCounter, delta),
            onDeadLetter: delta => Interlocked.Add(ref deadLetterCounter, delta));

        await using var host = BuildHost(services =>
        {
            services.AddSingleton(attempts);
            services.AddCommand<EnqueueEvent, EnqueueEventHandler>();
            services.AddIntegrationEvent<DeliverySampleEvent, FlakySampleProcessor>();
        });
        await host.StartAsync(token);

        var itemId = Guid.CreateVersion7();
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var dispatcher = scope.ServiceProvider.GetRequiredService<Dispatcher>();
            await dispatcher.SendAsync(new EnqueueEvent(itemId), token);
        }

        await using var broker = await new ConnectionFactory { Uri = platform.Broker }.CreateConnectionAsync(token);
        await using var channel = await broker.CreateChannelAsync(cancellationToken: token);

        await UntilAsync(async () =>
            await channel.MessageCountAsync("platform.events.dead", token).ConfigureAwait(false) == 1, token);

        Assert.Equal(5, attempts.Calls);
        Assert.Equal(4L, Volatile.Read(ref retryCounter));
        Assert.Equal(1L, Volatile.Read(ref deadLetterCounter));
        Assert.Equal(0L, await CountAsync(source, "SELECT count(*) FROM platform.inbox_messages", token));
        Assert.Equal(0, await ReadDeliveriesAsync(source, itemId, token));

        var deadLetter = await channel.BasicGetAsync("platform.events.dead", autoAck: true, token);
        Assert.NotNull(deadLetter);
        Assert.NotNull(deadLetter.BasicProperties.Headers);
        Assert.True(deadLetter.BasicProperties.Headers.TryGetValue("x-delivery-attempt", out var rawAttempt));
        Assert.Equal(4, Convert.ToInt32(rawAttempt, System.Globalization.CultureInfo.InvariantCulture));
        if (deadLetter.BasicProperties.Headers.TryGetValue("x-death", out var rawDeath) &&
            rawDeath is IList<object?> deathEntries)
        {
            Assert.True(deathEntries.Count <= 2,
                $"Expected broker x-death history to be dropped on retry republishes, found {deathEntries.Count} entries.");
        }

        await host.StopAsync(token);
    }

    [Fact]
    public async Task UnknownEventNameDeadLettersOnFirstDeliveryWithoutRetry()
    {
        using var timeLimit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeLimit.CancelAfter(TimeSpan.FromSeconds(45));
        var token = timeLimit.Token;

        await using var source = NpgsqlDataSource.Create(platform.Postgres);
        await ResetStateAsync(source, token);

        long retryCounter = 0;
        long deadLetterCounter = 0;
        using var meterListener = CreateCounterListener(
            onRetry: delta => Interlocked.Add(ref retryCounter, delta),
            onDeadLetter: delta => Interlocked.Add(ref deadLetterCounter, delta));

        await using var host = BuildHost(services =>
        {
            services.AddIntegrationEvent<DeliverySampleEvent, FlakySampleProcessor>();
            services.AddSingleton(new AttemptTracker(failCount: 0));
        });
        await host.StartAsync(token);

        await using var broker = await new ConnectionFactory { Uri = platform.Broker }.CreateConnectionAsync(token);
        await using var channel = await broker.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), token);

        var messageId = Guid.CreateVersion7();
        var properties = new BasicProperties
        {
            MessageId = messageId.ToString("D"),
            Type = "unknown.event.name",
            ContentType = "application/json",
            Persistent = true,
        };
        await channel.BasicPublishAsync(string.Empty, "platform.events", mandatory: true, properties,
            JsonSerializer.SerializeToUtf8Bytes(new DeliverySampleEvent(Guid.CreateVersion7())), token);

        await UntilAsync(async () =>
            await channel.MessageCountAsync("platform.events.dead", token).ConfigureAwait(false) == 1, token);

        Assert.Equal(0L, Volatile.Read(ref retryCounter));
        Assert.Equal(1L, Volatile.Read(ref deadLetterCounter));
        Assert.Equal(0u, await channel.MessageCountAsync("platform.events.retry", token));

        _ = await channel.BasicGetAsync("platform.events.dead", autoAck: true, token);
        await host.StopAsync(token);
    }

    [Fact]
    public async Task MalformedJsonPayloadDeadLettersOnFirstDeliveryWithoutRetry()
    {
        using var timeLimit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeLimit.CancelAfter(TimeSpan.FromSeconds(45));
        var token = timeLimit.Token;

        await using var source = NpgsqlDataSource.Create(platform.Postgres);
        await ResetStateAsync(source, token);

        long retryCounter = 0;
        long deadLetterCounter = 0;
        using var meterListener = CreateCounterListener(
            onRetry: delta => Interlocked.Add(ref retryCounter, delta),
            onDeadLetter: delta => Interlocked.Add(ref deadLetterCounter, delta));

        await using var host = BuildHost(services =>
        {
            services.AddIntegrationEvent<DeliverySampleEvent, FlakySampleProcessor>();
            services.AddSingleton(new AttemptTracker(failCount: 0));
        });
        await host.StartAsync(token);

        await using var broker = await new ConnectionFactory { Uri = platform.Broker }.CreateConnectionAsync(token);
        await using var channel = await broker.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), token);

        var properties = new BasicProperties
        {
            MessageId = Guid.CreateVersion7().ToString("D"),
            Type = DeliverySampleEvent.Name,
            ContentType = "application/json",
            Persistent = true,
        };
        await channel.BasicPublishAsync(string.Empty, "platform.events", mandatory: true, properties,
            Encoding.UTF8.GetBytes("{not-valid-json"), token);

        await UntilAsync(async () =>
            await channel.MessageCountAsync("platform.events.dead", token).ConfigureAwait(false) == 1, token);

        Assert.Equal(0L, Volatile.Read(ref retryCounter));
        Assert.Equal(1L, Volatile.Read(ref deadLetterCounter));
        Assert.Equal(0u, await channel.MessageCountAsync("platform.events.retry", token));

        _ = await channel.BasicGetAsync("platform.events.dead", autoAck: true, token);
        await host.StopAsync(token);
    }

    [Fact]
    public async Task RetryPublishFailureBacksOffBeforeRequeuingWhenRetryQueueIsMissing()
    {
        using var timeLimit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeLimit.CancelAfter(TimeSpan.FromSeconds(45));
        var token = timeLimit.Token;

        await using var source = NpgsqlDataSource.Create(platform.Postgres);
        await ResetStateAsync(source, token);

        var reconnectDelay = TimeSpan.FromMilliseconds(350);
        var tracker = new TimedAttemptTracker(failCount: 2);
        long retryCounter = 0;
        long deadLetterCounter = 0;
        using var meterListener = CreateCounterListener(
            onRetry: delta => Interlocked.Add(ref retryCounter, delta),
            onDeadLetter: delta => Interlocked.Add(ref deadLetterCounter, delta));

        await using var host = BuildHost(
            services =>
            {
                services.AddSingleton(tracker);
                services.AddCommand<EnqueueEvent, EnqueueEventHandler>();
                services.AddIntegrationEvent<DeliverySampleEvent, TimedFlakySampleProcessor>();
            },
            configureOptions: options => options.ReconnectDelay = reconnectDelay);
        await host.StartAsync(token);

        await using var broker = await new ConnectionFactory { Uri = platform.Broker }.CreateConnectionAsync(token);
        await using var channel = await broker.CreateChannelAsync(cancellationToken: token);

        await UntilAsync(async () =>
            await channel.ConsumerCountAsync("platform.events", token).ConfigureAwait(false) >= 1, token);

        _ = await channel.QueueDeleteAsync("platform.events.retry", ifUnused: false, ifEmpty: false, token);

        var itemId = Guid.CreateVersion7();
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var dispatcher = scope.ServiceProvider.GetRequiredService<Dispatcher>();
            await dispatcher.SendAsync(new EnqueueEvent(itemId), token);
        }

        await UntilAsync(async () =>
            await CountAsync(source, "SELECT count(*) FROM platform.inbox_messages", token).ConfigureAwait(false) == 1 &&
            await ReadDeliveriesAsync(source, itemId, token).ConfigureAwait(false) == 1, token);

        var timestamps = tracker.SnapshotTimestamps();
        Assert.Equal(3, timestamps.Length);
        var minimumExpectedGap = TimeSpan.FromMilliseconds(250);
        Assert.True(
            Stopwatch.GetElapsedTime(timestamps[0], timestamps[1]) >= minimumExpectedGap,
            $"Expected retry-publish failure to back off by at least {minimumExpectedGap.TotalMilliseconds}ms before first requeue.");
        Assert.True(
            Stopwatch.GetElapsedTime(timestamps[1], timestamps[2]) >= minimumExpectedGap,
            $"Expected retry-publish failure to back off by at least {minimumExpectedGap.TotalMilliseconds}ms before second requeue.");
        Assert.Equal(0L, Volatile.Read(ref retryCounter));
        Assert.Equal(0L, Volatile.Read(ref deadLetterCounter));

        await host.StopAsync(token);
    }

    [Fact]
    public async Task ReplayedDeadLetterFromBrokerReceivesFullRetryBudget()
    {
        using var timeLimit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeLimit.CancelAfter(TimeSpan.FromSeconds(60));
        var token = timeLimit.Token;

        await using var source = NpgsqlDataSource.Create(platform.Postgres);
        await ResetStateAsync(source, token);

        var attempts = new AttemptTracker(failCount: int.MaxValue);
        long retryCounter = 0;
        long deadLetterCounter = 0;
        using var meterListener = CreateCounterListener(
            onRetry: delta => Interlocked.Add(ref retryCounter, delta),
            onDeadLetter: delta => Interlocked.Add(ref deadLetterCounter, delta));

        await using var host = BuildHost(services =>
        {
            services.AddSingleton(attempts);
            services.AddCommand<EnqueueEvent, EnqueueEventHandler>();
            services.AddIntegrationEvent<DeliverySampleEvent, FlakySampleProcessor>();
        });
        await host.StartAsync(token);

        var itemId = Guid.CreateVersion7();
        await EnqueueSampleAsync(host.Services, itemId, token);

        await using var broker = await new ConnectionFactory { Uri = platform.Broker }.CreateConnectionAsync(token);
        await using var channel = await broker.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), token);

        await UntilAsync(async () =>
            await channel.MessageCountAsync("platform.events.dead", token).ConfigureAwait(false) == 1, token);

        var deadLetter = await channel.BasicGetAsync("platform.events.dead", autoAck: true, token);
        Assert.NotNull(deadLetter);
        Assert.NotNull(deadLetter.BasicProperties.Headers);
        Assert.Equal(4, Convert.ToInt32(deadLetter.BasicProperties.Headers["x-delivery-attempt"], CultureInfo.InvariantCulture));
        Assert.True(deadLetter.BasicProperties.Headers.ContainsKey("x-death"));

        attempts.Reset(failCount: 4);
        await RepublishDeadLetterAsync(channel, deadLetter, token);

        await UntilAsync(async () =>
            await CountAsync(source, "SELECT count(*) FROM platform.inbox_messages", token).ConfigureAwait(false) == 1 &&
            await ReadDeliveriesAsync(source, itemId, token).ConfigureAwait(false) == 1, token);

        Assert.Equal(5, attempts.Calls);
        Assert.Equal(8L, Volatile.Read(ref retryCounter));
        Assert.Equal(1L, Volatile.Read(ref deadLetterCounter));
        Assert.Equal(0u, await channel.MessageCountAsync("platform.events.dead", token));

        await host.StopAsync(token);
    }

    [Fact]
    public async Task DeliveryWithDeadLetterQueueXDeathHistoryReceivesFullRetryBudget()
    {
        using var timeLimit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeLimit.CancelAfter(TimeSpan.FromSeconds(45));
        var token = timeLimit.Token;

        await using var source = NpgsqlDataSource.Create(platform.Postgres);
        await ResetStateAsync(source, token);

        var attempts = new AttemptTracker(failCount: 4);
        long retryCounter = 0;
        long deadLetterCounter = 0;
        using var meterListener = CreateCounterListener(
            onRetry: delta => Interlocked.Add(ref retryCounter, delta),
            onDeadLetter: delta => Interlocked.Add(ref deadLetterCounter, delta));

        await using var host = BuildHost(services =>
        {
            services.AddSingleton(attempts);
            services.AddIntegrationEvent<DeliverySampleEvent, FlakySampleProcessor>();
        });
        await host.StartAsync(token);

        var itemId = Guid.CreateVersion7();
        await InsertDeliveryStateAsync(source, itemId, token);

        await using var broker = await new ConnectionFactory { Uri = platform.Broker }.CreateConnectionAsync(token);
        await using var channel = await broker.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), token);

        var replayedProperties = BuildDeadLetterQueueReplayProperties();
        await channel.BasicPublishAsync(string.Empty, "platform.events", mandatory: true,
            replayedProperties, JsonSerializer.SerializeToUtf8Bytes(new DeliverySampleEvent(itemId)), token);

        await UntilAsync(async () =>
            await CountAsync(source, "SELECT count(*) FROM platform.inbox_messages", token).ConfigureAwait(false) == 1 &&
            await ReadDeliveriesAsync(source, itemId, token).ConfigureAwait(false) == 1, token);

        Assert.Equal(5, attempts.Calls);
        Assert.Equal(4L, Volatile.Read(ref retryCounter));
        Assert.Equal(0L, Volatile.Read(ref deadLetterCounter));
        Assert.Equal(0u, await channel.MessageCountAsync("platform.events.dead", token));

        await host.StopAsync(token);
    }

    [Fact]
    public async Task AckFailureAfterSuccessfulHandlerDoesNotTriggerRetryOrRetryMetrics()
    {
        using var timeLimit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeLimit.CancelAfter(TimeSpan.FromSeconds(45));
        var token = timeLimit.Token;

        await using var managedBroker = BuildManagementBroker();
        await managedBroker.StartAsync(token);

        await using var source = NpgsqlDataSource.Create(platform.Postgres);
        await ResetStateAsync(source, token);

        var capturedLogs = new ConcurrentQueue<string>();
        var recordedActivities = new ConcurrentQueue<Activity>();
        using var activityListener = CreateActivityListener("AriadnevFeed.Tests.AckFailure", recordedActivities);
        using var loggerProvider = new CapturingLoggerProvider(capturedLogs);
        var processorState = new ConnectionDropOnFirstDeliveryState(ct => CloseAllBrokerConnectionsAsync(managedBroker, ct));
        long retryCounter = 0;
        long deadLetterCounter = 0;
        using var meterListener = CreateCounterListener(
            onRetry: delta => Interlocked.Add(ref retryCounter, delta),
            onDeadLetter: delta => Interlocked.Add(ref deadLetterCounter, delta));

        await using var host = BuildAckFailureHost(managedBroker.GetConnectionString(), processorState, loggerProvider);
        await host.StartAsync(token);

        await WaitForBrokerConnectionsAsync(managedBroker, minimumCount: 2, token);

        var itemId = Guid.CreateVersion7();
        await EnqueueSampleAsync(host.Services, itemId, token);

        await UntilAsync(() => Task.FromResult(
            capturedLogs.Any(line => line.Contains("Event delivery acknowledgement failed", StringComparison.Ordinal))), token);

        await using var broker = await new ConnectionFactory { Uri = new Uri(managedBroker.GetConnectionString()) }.CreateConnectionAsync(token);
        await using var channel = await broker.CreateChannelAsync(cancellationToken: token);

        await UntilAsync(async () =>
            await CountAsync(source, "SELECT count(*) FROM platform.inbox_messages", token).ConfigureAwait(false) == 1 &&
            await ReadDeliveriesAsync(source, itemId, token).ConfigureAwait(false) == 1 &&
            await channel.MessageCountAsync("platform.events", token).ConfigureAwait(false) == 0, token);

        Assert.Equal(1, processorState.Calls);
        Assert.Equal(0L, Volatile.Read(ref retryCounter));
        Assert.Equal(0L, Volatile.Read(ref deadLetterCounter));
        Assert.Equal(0u, await channel.MessageCountAsync("platform.events.retry", token));
        Assert.Equal(0u, await channel.MessageCountAsync("platform.events.dead", token));
        Assert.DoesNotContain(capturedLogs, line => line.Contains("Event delivery will retry", StringComparison.Ordinal));
        Assert.DoesNotContain(capturedLogs, line => line.Contains("Event retry republish failed", StringComparison.Ordinal));
        Assert.All(
            recordedActivities.Where(activity => string.Equals(activity.DisplayName, "process platform.events", StringComparison.Ordinal)),
            activity => Assert.NotEqual(ActivityStatusCode.Error, activity.Status));

        await host.StopAsync(token);
    }

    private WebApplication BuildAckFailureHost(
        string brokerConnectionString,
        ConnectionDropOnFirstDeliveryState processorState,
        ILoggerProvider loggerProvider)
    {
        var brokerSettings = new Dictionary<string, string?>(platform.ConnectionSettings, StringComparer.Ordinal)
        {
            ["ConnectionStrings:broker"] = brokerConnectionString,
        };

        return BuildHost(
            services =>
            {
                services.AddSingleton(processorState);
                services.AddCommand<EnqueueEvent, EnqueueEventHandler>();
                services.AddIntegrationEvent<DeliverySampleEvent, ConnectionDroppingProcessor>();
            },
            configurationOverrides: brokerSettings,
            configureBuilder: builder => builder.Logging.AddProvider(loggerProvider));
    }

    private static RabbitMqContainer BuildManagementBroker() =>
        new RabbitMqBuilder("rabbitmq:4.3.7-management")
            .WithPassword(Guid.NewGuid().ToString("N"))
            .WithPortBinding(15672, true)
            .Build();

    private static async Task<List<string>> WaitForBrokerConnectionsAsync(
        RabbitMqContainer broker,
        int minimumCount,
        CancellationToken token)
    {
        using var http = CreateManagementClient(broker, out var baseUrl);
        while (true)
        {
            var names = await ReadBrokerConnectionNamesAsync(http, baseUrl, token).ConfigureAwait(false);
            if (names.Count >= minimumCount)
            {
                return names;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), token).ConfigureAwait(false);
        }
    }

    private static async Task CloseAllBrokerConnectionsAsync(RabbitMqContainer broker, CancellationToken token)
    {
        using var http = CreateManagementClient(broker, out var baseUrl);
        var names = await ReadBrokerConnectionNamesAsync(http, baseUrl, token).ConfigureAwait(false);
        Assert.NotEmpty(names);

        foreach (var name in names)
        {
            using var closeResponse = await http.DeleteAsync(
                new Uri($"{baseUrl}/api/connections/{Uri.EscapeDataString(name)}"), token).ConfigureAwait(false);
            Assert.True(closeResponse.IsSuccessStatusCode || closeResponse.StatusCode == System.Net.HttpStatusCode.NotFound);
        }

        await Task.Delay(TimeSpan.FromMilliseconds(250), token).ConfigureAwait(false);
    }

    private static HttpClient CreateManagementClient(RabbitMqContainer broker, out string baseUrl)
    {
        var http = new HttpClient();
        var brokerUri = new Uri(broker.GetConnectionString());
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes(Uri.UnescapeDataString(brokerUri.UserInfo)));
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        baseUrl = $"http://{broker.Hostname}:{broker.GetMappedPublicPort(15672)}";
        return http;
    }

    private static async Task<List<string>> ReadBrokerConnectionNamesAsync(HttpClient http, string baseUrl, CancellationToken token)
    {
        using var listResponse = await http.GetAsync(new Uri($"{baseUrl}/api/connections"), token).ConfigureAwait(false);
        listResponse.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await listResponse.Content.ReadAsStringAsync(token).ConfigureAwait(false));
        var names = new List<string>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (item.TryGetProperty("name", out var nameProperty) && nameProperty.GetString() is { } name)
            {
                names.Add(name);
            }
        }

        return names;
    }

    private static async Task EnqueueSampleAsync(IServiceProvider services, Guid itemId, CancellationToken token)
    {
        var scope = services.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var dispatcher = scope.ServiceProvider.GetRequiredService<Dispatcher>();
            await dispatcher.SendAsync(new EnqueueEvent(itemId), token).ConfigureAwait(false);
        }
    }

    private static async Task InsertDeliveryStateAsync(NpgsqlDataSource source, Guid itemId, CancellationToken token)
    {
        var command = source.CreateCommand("INSERT INTO platform.delivery_test_state (id) VALUES (@id)");
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.AddWithValue("id", itemId);
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
    }

    private static async Task RepublishDeadLetterAsync(IChannel channel, BasicGetResult deadLetter, CancellationToken token)
    {
        var properties = new BasicProperties
        {
            MessageId = deadLetter.BasicProperties.MessageId,
            Type = deadLetter.BasicProperties.Type,
            ContentType = deadLetter.BasicProperties.ContentType,
            Persistent = true,
            Headers = new Dictionary<string, object?>(deadLetter.BasicProperties.Headers!, StringComparer.Ordinal),
        };
        await channel.BasicPublishAsync(string.Empty, "platform.events", mandatory: true,
            properties, deadLetter.Body, token).ConfigureAwait(false);
    }

    private static BasicProperties BuildDeadLetterQueueReplayProperties() =>
        new()
        {
            MessageId = Guid.CreateVersion7().ToString("D"),
            Type = DeliverySampleEvent.Name,
            ContentType = "application/json",
            Persistent = true,
            Headers = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["x-delivery-attempt"] = 4,
                ["x-death"] = new List<object?>
                {
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["queue"] = Encoding.UTF8.GetBytes("platform.events.dead"),
                        ["reason"] = Encoding.UTF8.GetBytes("rejected"),
                        ["count"] = 1L,
                    },
                },
            },
        };

    [Fact]
    public async Task EnqueueInsideActivityPropagatesTraceContextToPublisherAndConsumer()
    {
        using var timeLimit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeLimit.CancelAfter(TimeSpan.FromSeconds(45));
        var token = timeLimit.Token;

        await using var source = NpgsqlDataSource.Create(platform.Postgres);
        await ResetStateAsync(source, token);

        var recordedActivities = new ConcurrentQueue<Activity>();
        using var testSource = new ActivitySource("AriadnevFeed.Tests.MessagingTrace");
        using var listener = CreateActivityListener(testSource.Name, recordedActivities);

        var capturedConsumer = new TaskCompletionSource<CapturedTrace>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = BuildHost(services =>
        {
            services.AddSingleton(capturedConsumer);
            services.AddCommand<EnqueueEvent, EnqueueEventHandler>();
            services.AddIntegrationEvent<DeliverySampleEvent, TraceCapturingProcessor>();
        });
        await host.StartAsync(token);

        using (var rabbitProbe = new ActivitySource("RabbitMQ.Client.Test"))
        {
            Assert.False(rabbitProbe.HasListeners());
        }

        var (expectedTraceId, expectedEnqueueSpanId) = await EnqueueInsideActivityAsync(host.Services, testSource, Guid.CreateVersion7(), token);
        var consumerTrace = await capturedConsumer.Task.WaitAsync(token);
        Assert.Equal(expectedTraceId, consumerTrace.TraceId);
        Assert.Equal("vendor=test", consumerTrace.TraceState);

        await UntilAsync(() => Task.FromResult(
            recordedActivities.Any(activity => string.Equals(activity.DisplayName, "send platform.events", StringComparison.Ordinal)) &&
            recordedActivities.Any(activity => string.Equals(activity.DisplayName, "process platform.events", StringComparison.Ordinal))), token);

        AssertMessagingSpans(recordedActivities.ToArray(), expectedTraceId, expectedEnqueueSpanId, consumerTrace);
        await host.StopAsync(token);
    }

    private static ActivityListener CreateActivityListener(string testSourceName, ConcurrentQueue<Activity> recorded)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = activitySource =>
                string.Equals(activitySource.Name, "AriadnevFeed.Platform.Messaging", StringComparison.Ordinal) ||
                string.Equals(activitySource.Name, testSourceName, StringComparison.Ordinal),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = recorded.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private static async Task<(ActivityTraceId TraceId, ActivitySpanId SpanId)> EnqueueInsideActivityAsync(
        IServiceProvider services,
        ActivitySource source,
        Guid itemId,
        CancellationToken token)
    {
        using var enqueueActivity = source.StartActivity("test.enqueue", ActivityKind.Internal);
        Assert.NotNull(enqueueActivity);
        enqueueActivity.TraceStateString = "vendor=test";

        var scope = services.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var dispatcher = scope.ServiceProvider.GetRequiredService<Dispatcher>();
            await dispatcher.SendAsync(new EnqueueEvent(itemId), token).ConfigureAwait(false);
        }

        return (enqueueActivity.TraceId, enqueueActivity.SpanId);
    }

    private static void AssertMessagingSpans(
        Activity[] allActivities,
        ActivityTraceId expectedTraceId,
        ActivitySpanId expectedEnqueueSpanId,
        CapturedTrace consumerTrace)
    {
        var sendSpan = Assert.Single(allActivities, activity =>
            string.Equals(activity.Source.Name, "AriadnevFeed.Platform.Messaging", StringComparison.Ordinal) &&
            string.Equals(activity.DisplayName, "send platform.events", StringComparison.Ordinal));
        var processSpan = Assert.Single(allActivities, activity =>
            string.Equals(activity.Source.Name, "AriadnevFeed.Platform.Messaging", StringComparison.Ordinal) &&
            string.Equals(activity.DisplayName, "process platform.events", StringComparison.Ordinal));

        Assert.Equal(ActivityKind.Producer, sendSpan.Kind);
        Assert.Equal(expectedTraceId, sendSpan.TraceId);
        Assert.Equal(expectedEnqueueSpanId, sendSpan.ParentSpanId);
        Assert.Equal("vendor=test", sendSpan.TraceStateString);
        Assert.Equal("rabbitmq", sendSpan.GetTagItem("messaging.system"));
        Assert.Equal("platform.events", sendSpan.GetTagItem("messaging.destination.name"));
        Assert.Equal("send", sendSpan.GetTagItem("messaging.operation.type"));
        Assert.NotNull(sendSpan.GetTagItem("messaging.message.id"));

        Assert.Equal(ActivityKind.Consumer, processSpan.Kind);
        Assert.Equal(expectedTraceId, processSpan.TraceId);
        Assert.Equal(sendSpan.SpanId, processSpan.ParentSpanId);
        Assert.Equal("vendor=test", processSpan.TraceStateString);
        Assert.Equal(processSpan.SpanId, consumerTrace.SpanId);
        Assert.Equal(sendSpan.SpanId, consumerTrace.ParentSpanId);
        Assert.Equal("rabbitmq", processSpan.GetTagItem("messaging.system"));
        Assert.Equal("platform.events", processSpan.GetTagItem("messaging.destination.name"));
        Assert.Equal("process", processSpan.GetTagItem("messaging.operation.type"));
        Assert.Equal(sendSpan.GetTagItem("messaging.message.id"), processSpan.GetTagItem("messaging.message.id"));
    }

    private WebApplication BuildHost(
        Action<IServiceCollection> configureServices,
        Action<MessagingOptions>? configureOptions = null,
        IReadOnlyDictionary<string, string?>? configurationOverrides = null,
        Action<WebApplicationBuilder>? configureBuilder = null) =>
        IngestionHost.Build([], app =>
        {
            app.Configuration.AddInMemoryCollection(configurationOverrides ?? platform.ConnectionSettings);
            app.WebHost.UseUrls("http://127.0.0.1:0");
            Feed.TestHostExtensions.DisableBackgroundPolling(app.Services);
            app.Services.Configure<MessagingOptions>(options =>
            {
                options.InboxRetryDelay = TestRetryDelay;
                options.OutboxPollInterval = TimeSpan.FromMilliseconds(50);
                options.ReconnectDelay = TimeSpan.FromMilliseconds(50);
                configureOptions?.Invoke(options);
            });
            configureBuilder?.Invoke(app);
            configureServices(app.Services);
        });

    private async Task ResetStateAsync(NpgsqlDataSource source, CancellationToken token)
    {
        var setup = source.CreateCommand("""
            CREATE TABLE IF NOT EXISTS platform.delivery_test_state (id uuid PRIMARY KEY, deliveries integer NOT NULL DEFAULT 0);
            TRUNCATE TABLE platform.delivery_test_state, platform.outbox_messages, platform.inbox_messages;
            """);
        await using (setup.ConfigureAwait(false))
        {
            await setup.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }

        var broker = await new ConnectionFactory { Uri = platform.Broker }.CreateConnectionAsync(token).ConfigureAwait(false);
        await using (broker.ConfigureAwait(false))
        {
            foreach (var queue in QueueNames)
            {
                try
                {
                    var channel = await broker.CreateChannelAsync(cancellationToken: token).ConfigureAwait(false);
                    await using (channel.ConfigureAwait(false))
                    {
                        _ = await channel.QueuePurgeAsync(queue, token).ConfigureAwait(false);
                    }
                }
                catch (RabbitMQ.Client.Exceptions.OperationInterruptedException)
                {
                    // Queue does not exist yet on the first test in the fixture.
                }
            }
        }
    }

    private static readonly string[] QueueNames = ["platform.events", "platform.events.retry", "platform.events.dead"];

    private static MeterListener CreateCounterListener(Action<long> onRetry, Action<long> onDeadLetter)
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
        listener.SetMeasurementEventCallback<long>((instrument, measurement, _, _) =>
        {
            if (string.Equals(instrument.Name, "ariadnevfeed.inbox.retries", StringComparison.Ordinal))
            {
                onRetry(measurement);
            }
            else if (string.Equals(instrument.Name, "ariadnevfeed.inbox.dead_lettered", StringComparison.Ordinal))
            {
                onDeadLetter(measurement);
            }
        });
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
        var command = source.CreateCommand("SELECT deliveries FROM platform.delivery_test_state WHERE id = @id");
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

    private sealed class AttemptTracker(int failCount)
    {
        private int _failCount = failCount;
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public bool ShouldFailNext() => Interlocked.Increment(ref _calls) <= Volatile.Read(ref _failCount);

        public void Reset(int failCount)
        {
            Volatile.Write(ref _failCount, failCount);
            Interlocked.Exchange(ref _calls, 0);
        }
    }

    private sealed class TimedAttemptTracker(int failCount)
    {
        private readonly ConcurrentQueue<long> _timestamps = new();
        private int _calls;

        public bool ShouldFailNext()
        {
            _timestamps.Enqueue(Stopwatch.GetTimestamp());
            return Interlocked.Increment(ref _calls) <= failCount;
        }

        public long[] SnapshotTimestamps() => _timestamps.ToArray();
    }

    private sealed class ConnectionDropOnFirstDeliveryState(Func<CancellationToken, Task> dropConnections)
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public int RecordCall() => Interlocked.Increment(ref _calls);

        public Task DropConnectionsAsync(CancellationToken token) => dropConnections(token);
    }

    private sealed record CapturedTrace(
        ActivityTraceId TraceId,
        ActivitySpanId SpanId,
        ActivitySpanId ParentSpanId,
        string? TraceState);

    private sealed class CapturingLoggerProvider(ConcurrentQueue<string> entries) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new CapturingLogger(entries);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(ConcurrentQueue<string> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                entries.Enqueue(formatter(state, exception));
            }
        }
    }

    private sealed record EnqueueEvent(Guid Id) : ICommand;

    private sealed record DeliverySampleEvent(Guid Id) : IIntegrationEvent
    {
        public static string Name => "test.delivery-sample";
    }

    private sealed class EnqueueEventHandler(PlatformDbContext database, IOutbox outbox) : ICommandHandler<EnqueueEvent>
    {
        public async Task HandleAsync(EnqueueEvent command, CancellationToken cancellationToken)
        {
            await database.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO platform.delivery_test_state (id) VALUES ({command.Id})", cancellationToken).ConfigureAwait(false);
            outbox.Enqueue(new DeliverySampleEvent(command.Id));
        }
    }

    private sealed class FlakySampleProcessor(PlatformDbContext database, AttemptTracker tracker) : IIntegrationEventProcessor<DeliverySampleEvent>
    {
        public async Task HandleAsync(DeliverySampleEvent integrationEvent, CancellationToken cancellationToken)
        {
            if (tracker.ShouldFailNext())
            {
                throw new TimeoutException("Simulated transient dependency timeout.");
            }

            var updated = await database.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE platform.delivery_test_state SET deliveries = deliveries + 1 WHERE id = {integrationEvent.Id}",
                cancellationToken).ConfigureAwait(false);
            Assert.Equal(1, updated);
        }
    }

    private sealed class TimedFlakySampleProcessor(PlatformDbContext database, TimedAttemptTracker tracker)
        : IIntegrationEventProcessor<DeliverySampleEvent>
    {
        public async Task HandleAsync(DeliverySampleEvent integrationEvent, CancellationToken cancellationToken)
        {
            if (tracker.ShouldFailNext())
            {
                throw new TimeoutException("Simulated transient dependency timeout.");
            }

            var updated = await database.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE platform.delivery_test_state SET deliveries = deliveries + 1 WHERE id = {integrationEvent.Id}",
                cancellationToken).ConfigureAwait(false);
            Assert.Equal(1, updated);
        }
    }

    private sealed class ConnectionDroppingProcessor(PlatformDbContext database, ConnectionDropOnFirstDeliveryState state)
        : IIntegrationEventProcessor<DeliverySampleEvent>
    {
        public async Task HandleAsync(DeliverySampleEvent integrationEvent, CancellationToken cancellationToken)
        {
            var call = state.RecordCall();
            var updated = await database.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE platform.delivery_test_state SET deliveries = deliveries + 1 WHERE id = {integrationEvent.Id}",
                cancellationToken).ConfigureAwait(false);
            Assert.Equal(1, updated);

            if (call == 1)
            {
                await state.DropConnectionsAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private sealed class TraceCapturingProcessor(PlatformDbContext database, TaskCompletionSource<CapturedTrace> captured)
        : IIntegrationEventProcessor<DeliverySampleEvent>
    {
        public async Task HandleAsync(DeliverySampleEvent integrationEvent, CancellationToken cancellationToken)
        {
            var current = Activity.Current;
            if (current is not null)
            {
                captured.TrySetResult(new CapturedTrace(current.TraceId, current.SpanId, current.ParentSpanId, current.TraceStateString));
            }

            var updated = await database.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE platform.delivery_test_state SET deliveries = deliveries + 1 WHERE id = {integrationEvent.Id}",
                cancellationToken).ConfigureAwait(false);
            Assert.Equal(1, updated);
        }
    }
}
