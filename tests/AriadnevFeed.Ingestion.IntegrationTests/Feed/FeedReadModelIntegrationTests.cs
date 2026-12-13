using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using AriadnevFeed.Application;
using AriadnevFeed.Application.Feed;
using AriadnevFeed.Application.Ingestion;
using AriadnevFeed.Application.Ingestion.Events;
using AriadnevFeed.Application.Platform;
using AriadnevFeed.Infrastructure.Feed;
using AriadnevFeed.Infrastructure.Persistence;
using AriadnevFeed.Infrastructure.Platform;
using AriadnevFeed.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using RabbitMQ.Client;
using Xunit;

namespace AriadnevFeed.Ingestion.IntegrationTests.Feed;

public sealed class FeedReadModelIntegrationTests(PlatformContainers platform) : IClassFixture<PlatformContainers>
{
    private static readonly string[] QueueNames = ["platform.events", "platform.events.retry", "platform.events.dead"];

    [Fact]
    public async Task ExitPathStoresDiscoveredEntriesOnceAndPropagatesPollTraceToProcessingSpan()
    {
        using var timeLimit = CreateTimeout(60);
        var token = timeLimit.Token;

        await using var dataSource = NpgsqlDataSource.Create(platform.Postgres);
        await ResetStateAsync(dataSource, token);

        var feedState = new MutableFeedState(ReadFixture("sample-rss-v1.xml"), "\"etag-v1\"");
        await using var fixtureServer = await StartFeedServerAsync(feedState, token);

        var activities = new ConcurrentQueue<Activity>();
        using var activityListener = CreateActivityListener(activities);
        var metrics = new FeedMetricsRecorder();
        using var meterListener = CreateMeterListener(metrics);

        await using var host = BuildHost(fixtureServer.Url("/feed.xml"));
        await host.StartAsync(token);

        await UntilAsync(async () =>
            await CountAsync(dataSource, "SELECT count(*) FROM feed.items", token).ConfigureAwait(false) == 2 &&
            await CountAsync(dataSource, "SELECT count(*) FROM platform.inbox_messages", token).ConfigureAwait(false) == 2 &&
            activities.Count(a => string.Equals(a.DisplayName, "process platform.events", StringComparison.Ordinal)) >= 2,
            token);

        Assert.Equal(1L, await CountAsync(dataSource, "SELECT count(*) FROM feed.sources", token));
        Assert.Equal(2L, metrics.Created);
        Assert.Equal(0L, metrics.Revised);
        Assert.Equal(0L, metrics.Ignored);

        AssertSharedTrace(activities.ToArray());
        await AssertExitPathReadQueriesAsync(host.Services, token);
        await host.StopAsync(token);
    }

    [Fact]
    public async Task RedeliveringSameMessageIdLeavesSingleFeedItemAndInboxRow()
    {
        using var timeLimit = CreateTimeout(60);
        var token = timeLimit.Token;

        await using var dataSource = NpgsqlDataSource.Create(platform.Postgres);
        await ResetStateAsync(dataSource, token);

        var feedState = new MutableFeedState(ReadFixture("sample-rss-v1.xml"), "\"etag-v1\"");
        await using var fixtureServer = await StartFeedServerAsync(feedState, token);

        var metrics = new FeedMetricsRecorder();
        using var meterListener = CreateMeterListener(metrics);

        await using var host = BuildHost(fixtureServer.Url("/feed.xml"));
        await host.StartAsync(token);

        await UntilAsync(async () =>
            await CountAsync(dataSource, "SELECT count(*) FROM feed.items", token).ConfigureAwait(false) == 2 &&
            await CountAsync(dataSource, "SELECT count(*) FROM platform.inbox_messages", token).ConfigureAwait(false) == 2,
            token);

        var (firstMessageId, firstPayload) = await ReadFirstOutboxMessageAsync(dataSource, token);
        var sentinelEvent = CreateSyntheticEvent(
            Guid.CreateVersion7(),
            "sentinel-source",
            "sentinel-entry",
            "Sentinel Entry",
            "hash-sentinel",
            DateTimeOffset.UtcNow);

        await PublishRawAsync(firstMessageId, FeedEntryDiscovered.Name, firstPayload, token);
        await PublishEventAsync(Guid.CreateVersion7(), sentinelEvent, token);

        await UntilAsync(async () =>
            await CountAsync(dataSource, "SELECT count(*) FROM feed.items", token).ConfigureAwait(false) == 3,
            token);

        Assert.Equal(3L, await CountAsync(dataSource, "SELECT count(*) FROM platform.inbox_messages", token));
        Assert.Equal(1L, await CountAsync(dataSource, $"SELECT count(*) FROM platform.inbox_messages WHERE id = '{firstMessageId:D}'", token));
        Assert.Equal(3L, metrics.Created);
        Assert.Equal(0L, metrics.Revised);
        await host.StopAsync(token);
    }

    [Fact]
    public async Task RevisedEntryUpdatesContentKeepingIdAndListedAtAndIgnoresOlderRevision()
    {
        using var timeLimit = CreateTimeout(60);
        var token = timeLimit.Token;

        await using var dataSource = NpgsqlDataSource.Create(platform.Postgres);
        await ResetStateAsync(dataSource, token);

        var feedState = new MutableFeedState(ReadFixture("sample-rss-v1.xml"), "\"etag-v1\"");
        await using var fixtureServer = await StartFeedServerAsync(feedState, token);

        var metrics = new FeedMetricsRecorder();
        using var meterListener = CreateMeterListener(metrics);

        await using var host = BuildHost(fixtureServer.Url("/feed.xml"));
        await host.StartAsync(token);

        await UntilAsync(async () =>
            await CountAsync(dataSource, "SELECT count(*) FROM feed.items", token).ConfigureAwait(false) == 2,
            token);

        var initial = await ReadItemSnapshotAsync(dataSource, "sample-rss-2", token);
        Assert.Equal("Bai viet tieng Viet", initial.Title);

        feedState.Update(ReadFixture("sample-rss-v2.xml"), "\"etag-v2\"");
        await MakeSourceDueAsync(dataSource, "fixture-rss", token);

        var revised = await WaitForCommittedTitleAsync(dataSource, "sample-rss-2", "Bai viet tieng Viet (da cap nhat)", token);
        Assert.Equal(initial.Id, revised.Id);
        Assert.Equal(initial.ListedAt, revised.ListedAt);
        Assert.Equal("Bai viet tieng Viet (da cap nhat)", revised.Title);
        Assert.Equal("Noi dung tom tat moi cho bai viet thu hai.", revised.Excerpt);
        Assert.Equal(2L, await CountAsync(dataSource, "SELECT count(*) FROM feed.items", token));

        var staleEvent = new FeedEntryDiscovered(
            revised.SourceId,
            "fixture-rss",
            "Fixture RSS",
            new Uri("https://sample.example.com/"),
            "sample-rss-2",
            "Stale Reverted Title",
            new Uri("https://sample.example.com/posts/second"),
            "Stale excerpt",
            "vi",
            revised.ListedAt,
            "hash-stale-older",
            revised.ObservedAt.AddMinutes(-30));

        await PublishEventAsync(Guid.CreateVersion7(), staleEvent, token);
        await UntilAsync(async () => metrics.Ignored >= 1, token);

        var afterStale = await ReadItemSnapshotAsync(dataSource, "sample-rss-2", token);
        Assert.Equal(revised.Id, afterStale.Id);
        Assert.Equal(revised.ListedAt, afterStale.ListedAt);
        Assert.Equal("Bai viet tieng Viet (da cap nhat)", afterStale.Title);
        Assert.Equal("Noi dung tom tat moi cho bai viet thu hai.", afterStale.Excerpt);
        // Messages are handled one at a time, so the revision's count has landed before the stale one's.
        Assert.Equal(1L, metrics.Revised);
        Assert.Equal(1L, metrics.Ignored);
        await host.StopAsync(token);
    }

    [Fact]
    public async Task ListFeedItemsPagesThroughFortyFiveItemsWithoutDuplicatesOrGapsWhileHeadGrows()
    {
        using var timeLimit = CreateTimeout(60);
        var token = timeLimit.Token;

        await using var dataSource = NpgsqlDataSource.Create(platform.Postgres);
        await ResetStateAsync(dataSource, token);

        await using var host = BuildHostWithoutPolling();
        var sourceId = Guid.CreateVersion7();
        var baseTime = new DateTimeOffset(2026, 11, 23, 8, 0, 0, TimeSpan.Zero);

        await SeedItemsAsync(host.Services, sourceId, count: 45, baseTime, prefix: "initial", token);

        var expectedOrder = await ReadExpectedOrderedIdsAsync(dataSource, token);
        Assert.Equal(45, expectedOrder.Count);

        var collected = new List<Guid>(45);
        FeedItemPosition? cursor = null;

        var page1 = await DispatchListAsync(host.Services, cursor, limit: 20, token);
        Assert.Equal(20, page1.Items.Count);
        Assert.NotNull(page1.Next);
        collected.AddRange(page1.Items.Select(i => i.Id));

        await SeedItemsAsync(host.Services, sourceId, count: 3, baseTime.AddHours(4), prefix: "head-a", token);

        var page2 = await DispatchListAsync(host.Services, page1.Next, limit: 20, token);
        Assert.Equal(20, page2.Items.Count);
        Assert.NotNull(page2.Next);
        collected.AddRange(page2.Items.Select(i => i.Id));

        await SeedItemsAsync(host.Services, sourceId, count: 2, baseTime.AddHours(6), prefix: "head-b", token);

        var page3 = await DispatchListAsync(host.Services, page2.Next, limit: 20, token);
        Assert.Equal(5, page3.Items.Count);
        Assert.Null(page3.Next);
        collected.AddRange(page3.Items.Select(i => i.Id));

        Assert.Equal(expectedOrder, collected);
        Assert.Equal(45, collected.Distinct().Count());
    }

    [Fact]
    public async Task KeysetListQueryUsesDescendingIndexOnSeededDatabaseAndMigrationIsDiscovered()
    {
        using var timeLimit = CreateTimeout(60);
        var token = timeLimit.Token;

        var contexts = DatabaseMigrator.DiscoverContexts(typeof(PlatformDbContext).Assembly);
        Assert.Contains(typeof(FeedDbContext), contexts);

        await using var dataSource = NpgsqlDataSource.Create(platform.Postgres);
        await ResetStateAsync(dataSource, token);

        await using var host = BuildHostWithoutPolling();
        var sourceId = Guid.CreateVersion7();
        var baseTime = new DateTimeOffset(2026, 11, 23, 6, 0, 0, TimeSpan.Zero);
        await SeedBulkItemsAsync(dataSource, sourceId, count: 600, baseTime, token);

        var page1 = await DispatchListAsync(host.Services, after: null, limit: 20, token);
        Assert.Equal(20, page1.Items.Count);
        Assert.NotNull(page1.Next);

        var explainPlan = await ExplainKeysetQueryAsync(host.Services, dataSource, page1.Next, limit: 20, token);
        TestContext.Current.TestOutputHelper?.WriteLine(explainPlan);

        Assert.Contains("Index Scan", explainPlan, StringComparison.Ordinal);
        Assert.Contains("ix_items_listed_at_id", explainPlan, StringComparison.OrdinalIgnoreCase);
    }

    private static void AssertSharedTrace(Activity[] recorded)
    {
        var pollSpan = Assert.Single(recorded, a =>
            string.Equals(a.DisplayName, IngestionTelemetry.PollActivityName, StringComparison.Ordinal));
        var processSpans = recorded
            .Where(a => string.Equals(a.DisplayName, "process platform.events", StringComparison.Ordinal))
            .ToArray();

        Assert.Equal(2, processSpans.Length);
        Assert.All(processSpans, span => Assert.Equal(pollSpan.TraceId, span.TraceId));
    }

    private static async Task AssertExitPathReadQueriesAsync(IServiceProvider services, CancellationToken token)
    {
        var page = await DispatchListAsync(services, after: null, limit: 20, token).ConfigureAwait(false);
        Assert.Equal(2, page.Items.Count);
        Assert.Null(page.Next);
        Assert.True(page.Items[0].ListedAt >= page.Items[1].ListedAt);

        var scope = services.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var dispatcher = scope.ServiceProvider.GetRequiredService<Dispatcher>();
            var detail = await dispatcher.QueryAsync<GetFeedItem, FeedItemView?>(
                new GetFeedItem(page.Items[0].Id), token).ConfigureAwait(false);
            Assert.NotNull(detail);
            Assert.Equal("fixture-rss", detail.Source.Key);
            Assert.Equal("Fixture RSS", detail.Source.Name);
            Assert.Equal(new Uri("https://sample.example.com/"), detail.Source.SiteUrl);
        }
    }

    private static async Task<FeedItemPage> DispatchListAsync(
        IServiceProvider services,
        FeedItemPosition? after,
        int limit,
        CancellationToken token)
    {
        var scope = services.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var dispatcher = scope.ServiceProvider.GetRequiredService<Dispatcher>();
            return await dispatcher
                .QueryAsync<ListFeedItems, FeedItemPage>(new ListFeedItems(after, limit), token)
                .ConfigureAwait(false);
        }
    }

    private static async Task SeedItemsAsync(
        IServiceProvider services,
        Guid sourceId,
        int count,
        DateTimeOffset baseTime,
        string prefix,
        CancellationToken token)
    {
        for (var i = 0; i < count; i++)
        {
            // Give pairs of items the same ListedAt so keyset tie-breaking on Id DESC is exercised too.
            var listedAt = baseTime.AddMinutes(i / 2);
            var scope = services.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var unitOfWork = scope.ServiceProvider.GetRequiredService<UnitOfWork>();
                var processor = scope.ServiceProvider.GetRequiredService<IIntegrationEventProcessor<FeedEntryDiscovered>>();
                var evt = CreateSyntheticEvent(
                    sourceId,
                    "pagination-source",
                    string.Create(CultureInfo.InvariantCulture, $"{prefix}-{i}"),
                    string.Create(CultureInfo.InvariantCulture, $"Article {prefix} #{i}"),
                    string.Create(CultureInfo.InvariantCulture, $"hash-{prefix}-{i}"),
                    listedAt);
                await unitOfWork.ExecuteAsync(ct => processor.HandleAsync(evt, ct), token).ConfigureAwait(false);
            }
        }
    }

    private static async Task SeedBulkItemsAsync(
        NpgsqlDataSource dataSource,
        Guid sourceId,
        int count,
        DateTimeOffset baseTime,
        CancellationToken token)
    {
        var insertSource = dataSource.CreateCommand("""
            INSERT INTO feed.sources (id, key, name, site_url, updated_at)
            VALUES (@id, 'explain-source', 'Explain Source', 'https://explain.example.com/', @now);
            """);
        await using (insertSource.ConfigureAwait(false))
        {
            insertSource.Parameters.AddWithValue("id", sourceId);
            insertSource.Parameters.AddWithValue("now", baseTime);
            await insertSource.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }

        var insertItems = dataSource.CreateCommand("""
            INSERT INTO feed.items
                (id, source_id, external_id, title, original_url, excerpt, language,
                 published_at, listed_at, content_hash, observed_at, created_at, updated_at)
            SELECT
                gen_random_uuid(),
                @sourceId,
                'bulk-' || g,
                'Bulk Item ' || g,
                'https://explain.example.com/posts/' || g,
                'Excerpt for bulk item ' || g,
                'en',
                @baseTime + (g * interval '1 minute'),
                @baseTime + (g * interval '1 minute'),
                md5('bulk-' || g),
                @baseTime + (g * interval '1 minute'),
                @baseTime,
                @baseTime
            FROM generate_series(1, @count) AS g;
            ANALYZE feed.sources;
            ANALYZE feed.items;
            """);
        await using (insertItems.ConfigureAwait(false))
        {
            insertItems.Parameters.AddWithValue("sourceId", sourceId);
            insertItems.Parameters.AddWithValue("baseTime", baseTime);
            insertItems.Parameters.AddWithValue("count", count);
            await insertItems.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
    }

    private static async Task<string> ExplainKeysetQueryAsync(
        IServiceProvider services,
        NpgsqlDataSource dataSource,
        FeedItemPosition after,
        int limit,
        CancellationToken token)
    {
        var capture = new SqlCaptureInterceptor();
        var options = new DbContextOptionsBuilder<FeedDbContext>()
            .UseNpgsql(dataSource)
            .AddInterceptors(capture)
            .Options;

        var interceptedHost = IngestionHost.Build(["--environment", Environments.Development], app =>
        {
            app.Configuration.AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["ConnectionStrings:platform"] = dataSource.ConnectionString,
                ["ConnectionStrings:valkey"] = "localhost:6379",
                ["ConnectionStrings:broker"] = "amqp://guest:guest@localhost:5672/",
            });
            app.WebHost.UseUrls("http://127.0.0.1:0");
            app.Services.DisableBackgroundPolling();
            app.Services.AddScoped(_ => options);
        });
        await using (interceptedHost.ConfigureAwait(false))
        {
            var page2 = await DispatchListAsync(interceptedHost.Services, after, limit, token).ConfigureAwait(false);
            Assert.Equal(limit, page2.Items.Count);
        }
        Assert.False(string.IsNullOrWhiteSpace(capture.LastSql));
        Assert.Contains("listed_at", capture.LastSql, StringComparison.Ordinal);
        Assert.Contains(") < (", capture.LastSql, StringComparison.Ordinal);

        var lines = new List<string> { "Generated EF Core SQL:", capture.LastSql!, string.Empty, "EXPLAIN:" };
        var command = dataSource.CreateCommand("EXPLAIN (FORMAT TEXT)\n" + capture.LastSql);
        await using (command.ConfigureAwait(false))
        {
            foreach (var (name, value) in capture.LastParameters)
            {
                command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            }

            var dataReader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            await using (dataReader.ConfigureAwait(false))
            {
                while (await dataReader.ReadAsync(token).ConfigureAwait(false))
                {
                    lines.Add(dataReader.GetString(0));
                }
            }
        }

        _ = services;
        return string.Join(Environment.NewLine, lines);
    }

    private sealed class SqlCaptureInterceptor : DbCommandInterceptor
    {
        public string? LastSql { get; private set; }
        public List<(string Name, object? Value)> LastParameters { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            LastSql = command.CommandText;
            LastParameters.Clear();
            foreach (DbParameter parameter in command.Parameters)
            {
                LastParameters.Add((parameter.ParameterName, parameter.Value));
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private WebApplication BuildHost(Uri feedUrl)
    {
        var settings = new Dictionary<string, string?>(platform.ConnectionSettings, StringComparer.Ordinal)
        {
            ["Ingestion:PollTick"] = "00:00:00.100",
            ["Ingestion:BatchSize"] = "4",
            ["Ingestion:AllowPrivateAddresses"] = "true",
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
        });
    }

    private WebApplication BuildHostWithoutPolling() =>
        IngestionHost.Build(["--environment", Environments.Development], app =>
        {
            app.Configuration.AddInMemoryCollection(platform.ConnectionSettings);
            app.WebHost.UseUrls("http://127.0.0.1:0");
            app.Services.DisableBackgroundPolling();
        });

    private async Task ResetStateAsync(NpgsqlDataSource source, CancellationToken token)
    {
        var setup = source.CreateCommand("""
            TRUNCATE TABLE feed.items,
                           feed.sources,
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
                    // Queue may not exist before the first host starts.
                }
            }
        }
    }

    private async Task PublishEventAsync(Guid messageId, FeedEntryDiscovered evt, CancellationToken token) =>
        await PublishRawAsync(messageId, FeedEntryDiscovered.Name, JsonSerializer.SerializeToUtf8Bytes(evt), token)
            .ConfigureAwait(false);

    private async Task PublishRawAsync(Guid messageId, string eventName, byte[] payload, CancellationToken token)
    {
        var broker = await new ConnectionFactory { Uri = platform.Broker }.CreateConnectionAsync(token).ConfigureAwait(false);
        await using (broker.ConfigureAwait(false))
        {
            var channel = await broker.CreateChannelAsync(
                new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true),
                token).ConfigureAwait(false);
            await using (channel.ConfigureAwait(false))
            {
                var properties = new BasicProperties
                {
                    MessageId = messageId.ToString("D"),
                    Type = eventName,
                    ContentType = "application/json",
                    Persistent = true,
                };
                await channel.BasicPublishAsync(string.Empty, "platform.events", mandatory: true, properties, payload, token)
                    .ConfigureAwait(false);
            }
        }
    }

    private static FeedEntryDiscovered CreateSyntheticEvent(
        Guid sourceId,
        string sourceKey,
        string externalId,
        string title,
        string contentHash,
        DateTimeOffset timestamp) =>
        new(
            sourceId,
            sourceKey,
            "Synthetic Source",
            new Uri("https://synthetic.example.com/"),
            externalId,
            title,
            new Uri($"https://synthetic.example.com/posts/{externalId}"),
            "Synthetic excerpt",
            "en",
            timestamp,
            contentHash,
            timestamp);

    private static async Task<(Guid Id, byte[] Payload)> ReadFirstOutboxMessageAsync(
        NpgsqlDataSource source,
        CancellationToken token)
    {
        var command = source.CreateCommand("SELECT id, payload FROM platform.outbox_messages ORDER BY id LIMIT 1");
        await using (command.ConfigureAwait(false))
        {
            var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                Assert.True(await reader.ReadAsync(token).ConfigureAwait(false));
                return (reader.GetGuid(0), Encoding.UTF8.GetBytes(reader.GetString(1)));
            }
        }
    }

    private static async Task<ItemSnapshot> ReadItemSnapshotAsync(
        NpgsqlDataSource source,
        string externalId,
        CancellationToken token)
    {
        var command = source.CreateCommand("""
            SELECT id, source_id, title, excerpt, listed_at, observed_at
            FROM feed.items
            WHERE external_id = @externalId
            """);
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.AddWithValue("externalId", externalId);
            var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                Assert.True(await reader.ReadAsync(token).ConfigureAwait(false));
                return new ItemSnapshot(
                    reader.GetGuid(0),
                    reader.GetGuid(1),
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.GetFieldValue<DateTimeOffset>(4),
                    reader.GetFieldValue<DateTimeOffset>(5));
            }
        }
    }

    private static async Task<List<Guid>> ReadExpectedOrderedIdsAsync(NpgsqlDataSource source, CancellationToken token)
    {
        var ids = new List<Guid>();
        var command = source.CreateCommand("SELECT id FROM feed.items ORDER BY listed_at DESC, id DESC");
        await using (command.ConfigureAwait(false))
        {
            var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    ids.Add(reader.GetGuid(0));
                }
            }
        }

        return ids;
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

    private static async Task<long> CountAsync(NpgsqlDataSource source, string sql, CancellationToken token)
    {
        var command = source.CreateCommand(sql);
        await using (command.ConfigureAwait(false))
        {
            return Assert.IsType<long>(await command.ExecuteScalarAsync(token).ConfigureAwait(false));
        }
    }

    // Another connection sees a revision only once the inbox transaction that wrote it has committed.
    private static async Task<ItemSnapshot> WaitForCommittedTitleAsync(
        NpgsqlDataSource source,
        string externalId,
        string title,
        CancellationToken token)
    {
        while (true)
        {
            var snapshot = await ReadItemSnapshotAsync(source, externalId, token).ConfigureAwait(false);
            if (string.Equals(snapshot.Title, title, StringComparison.Ordinal))
            {
                return snapshot;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), token).ConfigureAwait(false);
        }
    }

    private static async Task UntilAsync(Func<Task<bool>> condition, CancellationToken token)
    {
        while (!await condition().ConfigureAwait(false))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), token).ConfigureAwait(false);
        }
    }

    private static CancellationTokenSource CreateTimeout(int seconds)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(seconds));
        return cts;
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

    private static MeterListener CreateMeterListener(FeedMetricsRecorder recorder)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, active) =>
            {
                if (string.Equals(instrument.Meter.Name, FeedTelemetry.MeterName, StringComparison.Ordinal))
                {
                    active.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, _, _) =>
            recorder.Record(instrument.Name, measurement));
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
            if (!string.IsNullOrEmpty(state.ETag) &&
                string.Equals(context.Request.Headers.IfNoneMatch.ToString(), state.ETag, StringComparison.Ordinal))
            {
                context.Response.StatusCode = StatusCodes.Status304NotModified;
                return;
            }

            if (!string.IsNullOrEmpty(state.ETag))
            {
                context.Response.Headers.ETag = state.ETag;
            }

            context.Response.ContentType = "application/rss+xml; charset=utf-8";
            await context.Response.WriteAsync(state.Body, cancellationToken).ConfigureAwait(false);
        });
        await app.StartAsync(cancellationToken).ConfigureAwait(false);
        return new FeedServer(app);
    }

    private sealed record ItemSnapshot(
        Guid Id,
        Guid SourceId,
        string Title,
        string? Excerpt,
        DateTimeOffset ListedAt,
        DateTimeOffset ObservedAt);

    private sealed class FeedServer(WebApplication app) : IAsyncDisposable
    {
        public Uri Url(string path) => new(new Uri(app.Urls.Single()), path);

        public async ValueTask DisposeAsync()
        {
            await app.StopAsync().ConfigureAwait(false);
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class MutableFeedState(string body, string? etag)
    {
        private readonly Lock _sync = new();
        private string _body = body;
        private string? _etag = etag;

        public string Body { get { lock (_sync) { return _body; } } }
        public string? ETag { get { lock (_sync) { return _etag; } } }

        public void Update(string newBody, string? newEtag)
        {
            lock (_sync)
            {
                _body = newBody;
                _etag = newEtag;
            }
        }
    }

    private sealed class FeedMetricsRecorder
    {
        private long _created;
        private long _revised;
        private long _ignored;

        public long Created => Volatile.Read(ref _created);
        public long Revised => Volatile.Read(ref _revised);
        public long Ignored => Volatile.Read(ref _ignored);

        public void Record(string name, long value)
        {
            if (string.Equals(name, FeedTelemetry.ItemsCreatedMetric, StringComparison.Ordinal))
            {
                Interlocked.Add(ref _created, value);
            }
            else if (string.Equals(name, FeedTelemetry.ItemsRevisedMetric, StringComparison.Ordinal))
            {
                Interlocked.Add(ref _revised, value);
            }
            else if (string.Equals(name, FeedTelemetry.RevisionsIgnoredMetric, StringComparison.Ordinal))
            {
                Interlocked.Add(ref _ignored, value);
            }
        }
    }
}
