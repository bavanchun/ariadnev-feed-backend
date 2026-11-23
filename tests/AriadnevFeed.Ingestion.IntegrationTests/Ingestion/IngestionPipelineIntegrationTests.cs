using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;
using AriadnevFeed.Application.Ingestion;
using AriadnevFeed.Application.Ingestion.Events;
using AriadnevFeed.Application.Platform;
using AriadnevFeed.Domain.Ingestion;
using AriadnevFeed.Infrastructure.Ingestion;
using AriadnevFeed.Infrastructure.Platform;
using AriadnevFeed.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using RabbitMQ.Client;
using Xunit;

namespace AriadnevFeed.Ingestion.IntegrationTests.Ingestion;

public sealed class IngestionPipelineIntegrationTests(PlatformContainers platform) : IClassFixture<PlatformContainers>
{
    private static readonly string[] QueueNames = ["platform.events", "platform.events.retry", "platform.events.dead"];

    [Fact]
    public async Task PollsFixturePublishesWithTraceHandlesNotModifiedAndDetectsChangedEntry()
    {
        using var timeLimit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeLimit.CancelAfter(TimeSpan.FromSeconds(60));
        var token = timeLimit.Token;

        await using var source = NpgsqlDataSource.Create(platform.Postgres);
        await ResetStateAsync(source, token);

        var feedState = new MutableFeedState(ReadFixture("sample-rss-v1.xml"), "\"etag-v1\"", new DateTimeOffset(2026, 11, 23, 9, 0, 0, TimeSpan.Zero));
        await using var fixtureServer = await StartFeedServerAsync(feedState, token);

        var pollActivities = new ConcurrentQueue<Activity>();
        using var activityListener = CreateActivityListener(pollActivities);
        var metrics = new MetricsRecorder();
        using var meterListener = CreateMeterListener(metrics);

        await using var host = BuildHost(fixtureServer.Url("/feed.xml"), allowPrivateAddresses: true);
        await host.StartAsync(token);

        await UntilAsync(async () =>
            await CountAsync(source, "SELECT count(*) FROM platform.test_discovered_entries", token).ConfigureAwait(false) == 2 &&
            await CountAsync(source, "SELECT count(*) FROM ingestion.seen_entries", token).ConfigureAwait(false) == 2 &&
            await CountAsync(source, "SELECT count(*) FROM platform.outbox_messages WHERE published_at IS NOT NULL", token).ConfigureAwait(false) == 2,
            token);

        var firstPollTraceId = Assert.Single(pollActivities, a => string.Equals(a.DisplayName, IngestionTelemetry.PollActivityName, StringComparison.Ordinal)).TraceId.ToString();
        var deliveredTraces = await ReadDeliveredTracesAsync(source, token);
        Assert.Equal(2, deliveredTraces.Count);
        Assert.All(deliveredTraces, traceId => Assert.Equal(firstPollTraceId, traceId));
        Assert.Equal(1L, metrics.Updated);
        Assert.Equal(2L, metrics.Discovered);
        Assert.Equal(1L, metrics.Skipped);

        // Make the source due again: server answers 304 Not Modified after verifying conditional headers.
        await MakeSourceDueAsync(source, "fixture-rss", token);
        await UntilAsync(() => Task.FromResult(metrics.NotModified >= 1), token);
        Assert.Equal("\"etag-v1\"", feedState.LastIfNoneMatch);
        Assert.False(string.IsNullOrWhiteSpace(feedState.LastIfModifiedSince));
        Assert.Equal(2L, await CountAsync(source, "SELECT count(*) FROM platform.outbox_messages", token));

        // Update one entry in the feed and make the source due again: exactly one new event is enqueued & delivered.
        feedState.Update(ReadFixture("sample-rss-v2.xml"), "\"etag-v2\"", new DateTimeOffset(2026, 11, 23, 10, 0, 0, TimeSpan.Zero));
        await MakeSourceDueAsync(source, "fixture-rss", token);
        await UntilAsync(async () =>
            await CountAsync(source, "SELECT count(*) FROM platform.test_discovered_entries", token).ConfigureAwait(false) == 3 &&
            await CountAsync(source, "SELECT count(*) FROM platform.outbox_messages WHERE published_at IS NOT NULL", token).ConfigureAwait(false) == 3,
            token);

        Assert.Equal(2L, await CountAsync(source, "SELECT count(*) FROM ingestion.seen_entries", token));
        await host.StopAsync(token);
    }

    [Fact]
    public async Task SchedulesBackoffOnServerErrorAndBlockedLoopbackSource()
    {
        using var timeLimit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeLimit.CancelAfter(TimeSpan.FromSeconds(45));
        var token = timeLimit.Token;

        await using var source = NpgsqlDataSource.Create(platform.Postgres);
        await ResetStateAsync(source, token);

        var errorState = new MutableFeedState(string.Empty, null, null) { StatusCode = StatusCodes.Status500InternalServerError };
        await using var fixtureServer = await StartFeedServerAsync(errorState, token);

        var metrics = new MetricsRecorder();
        using var meterListener = CreateMeterListener(metrics);

        await using (var errorHost = BuildHost(fixtureServer.Url("/feed.xml"), allowPrivateAddresses: true))
        {
            await errorHost.StartAsync(token);
            await UntilAsync(async () => await ReadFailuresAsync(source, "fixture-rss", token).ConfigureAwait(false) == 1, token);
            Assert.True(metrics.Failed >= 1);
            await errorHost.StopAsync(token);
        }

        await ResetStateAsync(source, token);
        await using (var guardedHost = BuildHost(fixtureServer.Url("/feed.xml"), allowPrivateAddresses: false))
        {
            await guardedHost.StartAsync(token);
            await UntilAsync(async () => await ReadFailuresAsync(source, "fixture-rss", token).ConfigureAwait(false) == 1, token);
            Assert.Equal(0L, await CountAsync(source, "SELECT count(*) FROM platform.outbox_messages", token));
            await guardedHost.StopAsync(token);
        }
    }

    [Fact]
    public async Task ConcurrentClaimersNeverClaimTheSameDueSource()
    {
        using var timeLimit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeLimit.CancelAfter(TimeSpan.FromSeconds(45));
        var token = timeLimit.Token;

        await using var dataSource = NpgsqlDataSource.Create(platform.Postgres);
        await ResetStateAsync(dataSource, token);

        var now = DateTimeOffset.UtcNow;
        await InsertDueSourcesAsync(dataSource, count: 6, now.AddMinutes(-5), token);

        await using var host = IngestionHost.Build(["--environment", Environments.Development], app =>
        {
            app.Configuration.AddInMemoryCollection(platform.ConnectionSettings);
            app.WebHost.UseUrls("http://127.0.0.1:0");
        });

        async Task<IReadOnlyList<Guid>> ClaimWorkerAsync()
        {
            var scope = host.Services.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var store = scope.ServiceProvider.GetRequiredService<IFeedSourceStore>();
                var claimed = await store.ClaimDueAsync(now, batchSize: 3, TimeSpan.FromSeconds(20), token).ConfigureAwait(false);
                return claimed.Select(s => s.Id).ToArray();
            }
        }

        var results = await Task.WhenAll(ClaimWorkerAsync(), ClaimWorkerAsync(), ClaimWorkerAsync());
        var allClaimed = results.SelectMany(batch => batch).ToArray();
        Assert.Equal(6, allClaimed.Length);
        Assert.Equal(6, allClaimed.Distinct().Count());
    }

    [Fact]
    public async Task MidBodyConnectionResetAndUnexpectedPollErrorRecordFailureAndExponentialBackoff()
    {
        using var timeLimit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeLimit.CancelAfter(TimeSpan.FromSeconds(45));
        var token = timeLimit.Token;

        await using var source = NpgsqlDataSource.Create(platform.Postgres);
        await ResetStateAsync(source, token);

        var resetState = new MutableFeedState(string.Empty, null, null) { AbortMidBody = true };
        await using var fixtureServer = await StartFeedServerAsync(resetState, token);

        var metrics = new MetricsRecorder();
        using var meterListener = CreateMeterListener(metrics);

        var startedAt = DateTimeOffset.UtcNow;
        await using (var resetHost = BuildHost(fixtureServer.Url("/feed.xml"), allowPrivateAddresses: true))
        {
            await resetHost.StartAsync(token);
            await UntilAsync(async () => await ReadFailuresAsync(source, "fixture-rss", token).ConfigureAwait(false) == 1, token);
            var firstNextFetch = await ReadNextFetchAtAsync(source, "fixture-rss", token);
            Assert.True(firstNextFetch >= startedAt + TimeSpan.FromMinutes(25));
            Assert.True(metrics.Failed >= 1);

            await MakeSourceDueAsync(source, "fixture-rss", token);
            await UntilAsync(async () => await ReadFailuresAsync(source, "fixture-rss", token).ConfigureAwait(false) == 2, token);
            var secondNextFetch = await ReadNextFetchAtAsync(source, "fixture-rss", token);
            Assert.True(secondNextFetch >= startedAt + TimeSpan.FromMinutes(55));
            await resetHost.StopAsync(token);
        }

        await ResetStateAsync(source, token);
        var failedBeforeUnexpected = metrics.Failed;
        var unexpectedStartedAt = DateTimeOffset.UtcNow;
        await using var throwingHost = BuildHost(
            fixtureServer.Url("/feed.xml"),
            allowPrivateAddresses: true,
            configureServices: services => services.AddScoped<IFeedFetcher, ThrowingFeedFetcher>());
        await throwingHost.StartAsync(token);
        await UntilAsync(async () => await ReadFailuresAsync(source, "fixture-rss", token).ConfigureAwait(false) == 1, token);
        var unexpectedNextFetch = await ReadNextFetchAtAsync(source, "fixture-rss", token);
        Assert.True(unexpectedNextFetch >= unexpectedStartedAt + TimeSpan.FromMinutes(25));
        Assert.True(metrics.Failed > failedBeforeUnexpected);
        await throwingHost.StopAsync(token);
    }

    [Fact]
    public async Task PollerClaimsBatchWithLeaseCoveringEntireBatchFetchBudget()
    {
        using var timeLimit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeLimit.CancelAfter(TimeSpan.FromSeconds(45));
        var token = timeLimit.Token;

        await using var source = NpgsqlDataSource.Create(platform.Postgres);
        await ResetStateAsync(source, token);

        var blockingFetcher = new BlockingFeedFetcher();
        var startedAt = DateTimeOffset.UtcNow;
        await using var host = BuildHost(
            new Uri("https://sample.example.com/feed.xml"),
            allowPrivateAddresses: true,
            extraSettings: new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["Ingestion:BatchSize"] = "4",
                ["Ingestion:FetchTimeout"] = "00:00:15",
            },
            configureServices: services => services.AddSingleton<IFeedFetcher>(blockingFetcher));

        await host.StartAsync(token);
        try
        {
            await blockingFetcher.FirstFetchStarted.WaitAsync(token);
            var claimedNextFetch = await ReadNextFetchAtAsync(source, "fixture-rss", token);
            Assert.True(claimedNextFetch >= startedAt + TimeSpan.FromSeconds(55));

            await using var scope = host.Services.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IFeedSourceStore>();
            var reclaimedEarly = await store.ClaimDueAsync(
                startedAt + TimeSpan.FromSeconds(20),
                batchSize: 4,
                TimeSpan.FromSeconds(60),
                token);
            Assert.Empty(reclaimedEarly);
        }
        finally
        {
            blockingFetcher.Release();
            await host.StopAsync(token);
        }
    }

    private WebApplication BuildHost(
        Uri feedUrl,
        bool allowPrivateAddresses,
        IReadOnlyDictionary<string, string?>? extraSettings = null,
        Action<IServiceCollection>? configureServices = null)
    {
        var settings = new Dictionary<string, string?>(platform.ConnectionSettings, StringComparer.Ordinal)
        {
            ["Ingestion:PollTick"] = "00:00:00.100",
            ["Ingestion:BatchSize"] = "4",
            ["Ingestion:AllowPrivateAddresses"] = allowPrivateAddresses ? "true" : "false",
            ["Ingestion:Sources:0:Key"] = "fixture-rss",
            ["Ingestion:Sources:0:Name"] = "Fixture RSS",
            ["Ingestion:Sources:0:FeedUrl"] = feedUrl.AbsoluteUri,
            ["Ingestion:Sources:0:SiteUrl"] = "https://sample.example.com/",
            ["Ingestion:Sources:0:Language"] = "en",
            ["Ingestion:Sources:0:PollIntervalMinutes"] = "15",
            ["Ingestion:Sources:0:ApprovedOn"] = "2026-11-23",
            ["Ingestion:Sources:0:Licence"] = "CC-BY-4.0",
            ["Ingestion:Sources:0:TermsUrl"] = "https://sample.example.com/terms",
            ["Ingestion:Sources:0:ExcerptPermitted"] = "true",
            ["Ingestion:Sources:0:ExcerptMaxLength"] = "500",
        };
        if (extraSettings is not null)
        {
            foreach (var entry in extraSettings)
            {
                settings[entry.Key] = entry.Value;
            }
        }

        return IngestionHost.Build(["--environment", Environments.Development], app =>
        {
            app.Configuration.AddInMemoryCollection(settings);
            app.WebHost.UseUrls("http://127.0.0.1:0");
            app.Services.Configure<MessagingOptions>(options =>
            {
                options.OutboxPollInterval = TimeSpan.FromMilliseconds(50);
                options.ReconnectDelay = TimeSpan.FromMilliseconds(50);
                options.InboxRetryDelay = TimeSpan.FromMilliseconds(200);
            });
            app.Services.AddScoped<IIntegrationEventProcessor<FeedEntryDiscovered>, DiscoveredEntryRecorder>();
            configureServices?.Invoke(app.Services);
        });
    }

    private async Task ResetStateAsync(NpgsqlDataSource source, CancellationToken token)
    {
        var setup = source.CreateCommand("""
            CREATE TABLE IF NOT EXISTS platform.test_discovered_entries (
                id uuid PRIMARY KEY,
                source_key text NOT NULL,
                external_id text NOT NULL,
                title text NOT NULL,
                trace_id text NOT NULL
            );
            TRUNCATE TABLE platform.test_discovered_entries,
                           platform.outbox_messages,
                           platform.inbox_messages,
                           ingestion.seen_entries,
                           ingestion.sources;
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
                    // Queue may not exist yet before the first host starts.
                }
            }
        }
    }

    private static async Task InsertDueSourcesAsync(NpgsqlDataSource source, int count, DateTimeOffset dueAt, CancellationToken token)
    {
        for (var i = 0; i < count; i++)
        {
            var command = source.CreateCommand("""
                INSERT INTO ingestion.sources
                    (id, key, name, feed_url, site_url, language, poll_interval_seconds, enabled,
                     excerpt_permitted, excerpt_max_length, next_fetch_at, consecutive_failures)
                VALUES
                    (@id, @key, @name, @feedUrl, @siteUrl, 'en', 900, TRUE, TRUE, 500, @nextFetchAt, 0);
                """);
            await using (command.ConfigureAwait(false))
            {
                command.Parameters.AddWithValue("id", Guid.CreateVersion7());
                command.Parameters.AddWithValue("key", string.Create(CultureInfo.InvariantCulture, $"concurrent-source-{i}"));
                command.Parameters.AddWithValue("name", string.Create(CultureInfo.InvariantCulture, $"Concurrent Source {i}"));
                command.Parameters.AddWithValue("feedUrl", string.Create(CultureInfo.InvariantCulture, $"https://example.com/feed-{i}.xml"));
                command.Parameters.AddWithValue("siteUrl", "https://example.com/");
                command.Parameters.AddWithValue("nextFetchAt", dueAt);
                await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
        }
    }

    private static async Task MakeSourceDueAsync(NpgsqlDataSource source, string key, CancellationToken token)
    {
        var command = source.CreateCommand("UPDATE ingestion.sources SET next_fetch_at = @due WHERE key = @key");
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.AddWithValue("due", DateTimeOffset.UtcNow.AddMinutes(-1));
            command.Parameters.AddWithValue("key", key);
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
    }

    private static async Task<int> ReadFailuresAsync(NpgsqlDataSource source, string key, CancellationToken token)
    {
        var command = source.CreateCommand("SELECT consecutive_failures FROM ingestion.sources WHERE key = @key");
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.AddWithValue("key", key);
            var raw = await command.ExecuteScalarAsync(token).ConfigureAwait(false);
            return raw is int value ? value : 0;
        }
    }

    private static async Task<DateTimeOffset> ReadNextFetchAtAsync(NpgsqlDataSource source, string key, CancellationToken token)
    {
        var command = source.CreateCommand("SELECT next_fetch_at FROM ingestion.sources WHERE key = @key");
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.AddWithValue("key", key);
            var raw = await command.ExecuteScalarAsync(token).ConfigureAwait(false);
            return raw switch
            {
                DateTimeOffset dto => dto,
                DateTime dt => new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)),
                _ => throw new InvalidOperationException($"Unexpected next_fetch_at value type: {raw?.GetType().FullName ?? "null"}."),
            };
        }
    }

    private static async Task<List<string>> ReadDeliveredTracesAsync(NpgsqlDataSource source, CancellationToken token)
    {
        var traces = new List<string>();
        var command = source.CreateCommand("SELECT trace_id FROM platform.test_discovered_entries");
        await using (command.ConfigureAwait(false))
        {
            var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    traces.Add(reader.GetString(0));
                }
            }
        }

        return traces;
    }

    private static async Task<long> CountAsync(NpgsqlDataSource source, string sql, CancellationToken token)
    {
        var command = source.CreateCommand(sql);
        await using (command.ConfigureAwait(false))
        {
            return Assert.IsType<long>(await command.ExecuteScalarAsync(token).ConfigureAwait(false));
        }
    }

    private static async Task UntilAsync(Func<Task<bool>> condition, CancellationToken token)
    {
        while (!await condition().ConfigureAwait(false))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), token).ConfigureAwait(false);
        }
    }

    private static ActivityListener CreateActivityListener(ConcurrentQueue<Activity> recorded)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source =>
                string.Equals(source.Name, IngestionTelemetry.SourceName, StringComparison.Ordinal) ||
                string.Equals(source.Name, "AriadnevFeed.Platform.Messaging", StringComparison.Ordinal),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = recorded.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private static MeterListener CreateMeterListener(MetricsRecorder recorder)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, active) =>
            {
                if (string.Equals(instrument.Meter.Name, IngestionTelemetry.SourceName, StringComparison.Ordinal))
                {
                    active.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
            recorder.Record(instrument.Name, measurement, tags));
        listener.Start();
        return listener;
    }

    private static string ReadFixture(string fileName) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "rss", fileName), Encoding.UTF8);

    private static async Task<FeedServer> StartFeedServerAsync(MutableFeedState state, CancellationToken cancellationToken)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        app.MapGet("/feed.xml", async context =>
        {
            var ifNoneMatch = context.Request.Headers.IfNoneMatch.ToString();
            var ifModifiedSince = context.Request.Headers.IfModifiedSince.ToString();
            state.RecordConditionalHeaders(ifNoneMatch, ifModifiedSince);

            if (state.AbortMidBody)
            {
                context.Response.ContentType = "application/rss+xml; charset=utf-8";
                context.Response.ContentLength = 4096;
                await context.Response.WriteAsync("<?xml version=\"1.0\"?><rss><channel>", cancellationToken).ConfigureAwait(false);
                await context.Response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
                context.Abort();
                return;
            }

            if (state.StatusCode != StatusCodes.Status200OK)
            {
                context.Response.StatusCode = state.StatusCode;
                return;
            }

            if (!string.IsNullOrEmpty(state.ETag) && string.Equals(ifNoneMatch, state.ETag, StringComparison.Ordinal))
            {
                context.Response.StatusCode = StatusCodes.Status304NotModified;
                return;
            }

            if (!string.IsNullOrEmpty(state.ETag))
            {
                context.Response.Headers.ETag = state.ETag;
            }

            if (state.LastModified is { } lastModified)
            {
                context.Response.Headers.LastModified = lastModified.ToString("R", CultureInfo.InvariantCulture);
            }

            context.Response.ContentType = "application/rss+xml; charset=utf-8";
            await context.Response.WriteAsync(state.Body, cancellationToken).ConfigureAwait(false);
        });
        await app.StartAsync(cancellationToken).ConfigureAwait(false);
        return new FeedServer(app);
    }

    private sealed class FeedServer(WebApplication app) : IAsyncDisposable
    {
        public Uri Url(string path) => new(new Uri(app.Urls.Single()), path);

        public async ValueTask DisposeAsync()
        {
            await app.StopAsync().ConfigureAwait(false);
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class MutableFeedState(string body, string? etag, DateTimeOffset? lastModified)
    {
        private readonly Lock _sync = new();
        private string _body = body;
        private string? _etag = etag;
        private DateTimeOffset? _lastModified = lastModified;
        private string? _lastIfNoneMatch;
        private string? _lastIfModifiedSince;

        public int StatusCode { get; set; } = StatusCodes.Status200OK;

        public bool AbortMidBody { get; set; }

        public string Body
        {
            get { lock (_sync) { return _body; } }
        }

        public string? ETag
        {
            get { lock (_sync) { return _etag; } }
        }

        public DateTimeOffset? LastModified
        {
            get { lock (_sync) { return _lastModified; } }
        }

        public string? LastIfNoneMatch
        {
            get { lock (_sync) { return _lastIfNoneMatch; } }
        }

        public string? LastIfModifiedSince
        {
            get { lock (_sync) { return _lastIfModifiedSince; } }
        }

        public void Update(string newBody, string? newEtag, DateTimeOffset? newLastModified)
        {
            lock (_sync)
            {
                _body = newBody;
                _etag = newEtag;
                _lastModified = newLastModified;
            }
        }

        public void RecordConditionalHeaders(string? ifNoneMatch, string? ifModifiedSince)
        {
            lock (_sync)
            {
                _lastIfNoneMatch = ifNoneMatch;
                _lastIfModifiedSince = ifModifiedSince;
            }
        }
    }

    private sealed class MetricsRecorder
    {
        private long _updated;
        private long _notModified;
        private long _failed;
        private long _discovered;
        private long _skipped;

        public long Updated => Volatile.Read(ref _updated);
        public long NotModified => Volatile.Read(ref _notModified);
        public long Failed => Volatile.Read(ref _failed);
        public long Discovered => Volatile.Read(ref _discovered);
        public long Skipped => Volatile.Read(ref _skipped);

        public void Record(string name, long value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            if (string.Equals(name, IngestionTelemetry.EntriesDiscoveredMetric, StringComparison.Ordinal))
            {
                Interlocked.Add(ref _discovered, value);
                return;
            }

            if (string.Equals(name, IngestionTelemetry.EntriesSkippedMetric, StringComparison.Ordinal))
            {
                Interlocked.Add(ref _skipped, value);
                return;
            }

            if (!string.Equals(name, IngestionTelemetry.FetchesMetric, StringComparison.Ordinal))
            {
                return;
            }

            foreach (var tag in tags)
            {
                if (!string.Equals(tag.Key, IngestionTelemetry.OutcomeTag, StringComparison.Ordinal))
                {
                    continue;
                }

                if (string.Equals(tag.Value as string, IngestionTelemetry.OutcomeUpdated, StringComparison.Ordinal))
                {
                    Interlocked.Add(ref _updated, value);
                }
                else if (string.Equals(tag.Value as string, IngestionTelemetry.OutcomeNotModified, StringComparison.Ordinal))
                {
                    Interlocked.Add(ref _notModified, value);
                }
                else if (string.Equals(tag.Value as string, IngestionTelemetry.OutcomeFailed, StringComparison.Ordinal))
                {
                    Interlocked.Add(ref _failed, value);
                }
            }
        }
    }

    private sealed class DiscoveredEntryRecorder(PlatformDbContext database)
        : IIntegrationEventProcessor<FeedEntryDiscovered>
    {
        public Task HandleAsync(FeedEntryDiscovered integrationEvent, CancellationToken cancellationToken)
        {
            var traceId = Activity.Current?.TraceId.ToString() ?? string.Empty;
            var id = Guid.CreateVersion7();
            return database.Database.ExecuteSqlInterpolatedAsync(
                $"""
                INSERT INTO platform.test_discovered_entries (id, source_key, external_id, title, trace_id)
                VALUES ({id}, {integrationEvent.SourceKey}, {integrationEvent.ExternalId}, {integrationEvent.Title}, {traceId})
                """,
                cancellationToken);
        }
    }

    private sealed class ThrowingFeedFetcher : IFeedFetcher
    {
        public Task<FeedFetchResult> FetchAsync(FeedSource source, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Simulated unexpected fetcher exception.");
    }

    private sealed class BlockingFeedFetcher : IFeedFetcher
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task FirstFetchStarted => _started.Task;

        public void Release() => _release.TrySetResult();

        public async Task<FeedFetchResult> FetchAsync(FeedSource source, CancellationToken cancellationToken)
        {
            _started.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return FeedFetchResult.NotModified(source.ETag, source.LastModified);
        }
    }
}
