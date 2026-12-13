using System.Diagnostics.Metrics;
using AriadnevFeed.Application.Feed;
using AriadnevFeed.Application.Ingestion.Events;
using AriadnevFeed.Application.Platform;
using AriadnevFeed.Domain.Feed;
using Xunit;

namespace AriadnevFeed.Application.Tests.Feed;

public sealed class FeedEntryDiscoveredProcessorTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task CreatesItemAndUpdatesSourceSummaryOnFirstEvent()
    {
        var store = new InMemoryFeedStore();
        var clock = new AdjustableTimeProvider(BaseTime);
        var afterCommit = new DeferredAfterCommit();
        var processor = new FeedEntryDiscoveredProcessor(store, afterCommit, clock);
        var metrics = new FeedMetricsProbe();
        using var listener = CreateMeterListener(metrics);

        var sourceId = Guid.CreateVersion7(BaseTime);
        await processor.HandleAsync(CreateEvent(sourceId, "First Title", "First excerpt", "hash-v1", BaseTime), TestContext.Current.CancellationToken);
        afterCommit.Commit();

        var stored = Assert.Single(store.Items.Values);
        Assert.Equal(7, stored.Id.Version);
        Assert.Equal("First Title", stored.Title);
        Assert.Equal("web.dev Blog", store.Sources[sourceId].Name);
        Assert.Equal(1L, metrics.Created);
        Assert.Equal(0L, metrics.Revised);
        Assert.Equal(0L, metrics.Ignored);
    }

    [Fact]
    public async Task RevisesItemOnNewerChangedEventAndIgnoresOlderOrIdenticalEvents()
    {
        var store = new InMemoryFeedStore();
        var clock = new AdjustableTimeProvider(BaseTime);
        var afterCommit = new DeferredAfterCommit();
        var processor = new FeedEntryDiscoveredProcessor(store, afterCommit, clock);
        var metrics = new FeedMetricsProbe();
        using var listener = CreateMeterListener(metrics);

        var sourceId = Guid.CreateVersion7(BaseTime);
        var first = CreateEvent(sourceId, "First Title", "First excerpt", "hash-v1", BaseTime);
        await processor.HandleAsync(first, TestContext.Current.CancellationToken);
        afterCommit.Commit();

        var stored = Assert.Single(store.Items.Values);
        var originalId = stored.Id;
        var originalListedAt = stored.ListedAt;

        clock.Advance(TimeSpan.FromMinutes(15));
        var revised = first with
        {
            SourceName = "web.dev Official Blog",
            Title = "Updated Title",
            Excerpt = "Updated excerpt",
            ContentHash = "hash-v2",
            ObservedAt = BaseTime.AddMinutes(15),
        };
        await processor.HandleAsync(revised, TestContext.Current.CancellationToken);
        afterCommit.Commit();

        Assert.Equal(originalId, stored.Id);
        Assert.Equal(originalListedAt, stored.ListedAt);
        Assert.Equal("Updated Title", stored.Title);
        Assert.Equal("Updated excerpt", stored.Excerpt);
        Assert.Equal("web.dev Official Blog", store.Sources[sourceId].Name);

        var older = first with { Title = "Stale Title", ContentHash = "hash-v0", ObservedAt = BaseTime.AddMinutes(-10) };
        var sameHash = revised with { ObservedAt = BaseTime.AddMinutes(30) };
        await processor.HandleAsync(older, TestContext.Current.CancellationToken);
        await processor.HandleAsync(sameHash, TestContext.Current.CancellationToken);
        afterCommit.Commit();

        Assert.Equal("Updated Title", stored.Title);
        Assert.Equal("web.dev Official Blog", store.Sources[sourceId].Name);
        Assert.Equal(1L, metrics.Created);
        Assert.Equal(1L, metrics.Revised);
        Assert.Equal(2L, metrics.Ignored);
    }

    [Fact]
    public async Task CountsCreatedRevisedAndIgnoredItemsOnlyAfterTheTransactionCommits()
    {
        var store = new InMemoryFeedStore();
        var clock = new AdjustableTimeProvider(BaseTime);
        var afterCommit = new DeferredAfterCommit();
        var processor = new FeedEntryDiscoveredProcessor(store, afterCommit, clock);
        var metrics = new FeedMetricsProbe();
        using var listener = CreateMeterListener(metrics);

        var first = CreateEvent(Guid.CreateVersion7(BaseTime), "First Title", "First excerpt", "hash-v1", BaseTime);
        await processor.HandleAsync(first, TestContext.Current.CancellationToken);
        await processor.HandleAsync(first with { Title = "Updated Title", ContentHash = "hash-v2", ObservedAt = BaseTime.AddMinutes(5) }, TestContext.Current.CancellationToken);
        await processor.HandleAsync(first with { ObservedAt = BaseTime.AddMinutes(-5) }, TestContext.Current.CancellationToken);

        Assert.Equal(0L, metrics.Created);
        Assert.Equal(0L, metrics.Revised);
        Assert.Equal(0L, metrics.Ignored);

        afterCommit.Commit();

        Assert.Equal(1L, metrics.Created);
        Assert.Equal(1L, metrics.Revised);
        Assert.Equal(1L, metrics.Ignored);
    }

    [Fact]
    public async Task CountsNothingWhenTheTransactionRollsBack()
    {
        var store = new InMemoryFeedStore();
        var afterCommit = new DeferredAfterCommit();
        var processor = new FeedEntryDiscoveredProcessor(store, afterCommit, new AdjustableTimeProvider(BaseTime));
        var metrics = new FeedMetricsProbe();
        using var listener = CreateMeterListener(metrics);

        await processor.HandleAsync(
            CreateEvent(Guid.CreateVersion7(BaseTime), "First Title", "First excerpt", "hash-v1", BaseTime),
            TestContext.Current.CancellationToken);
        afterCommit.RollBack();
        afterCommit.Commit();

        Assert.Equal(0L, metrics.Created);
    }

    private static FeedEntryDiscovered CreateEvent(
        Guid sourceId,
        string title,
        string? excerpt,
        string contentHash,
        DateTimeOffset observedAt) =>
        new(
            sourceId,
            "web-dev-blog",
            "web.dev Blog",
            new Uri("https://web.dev/blog/"),
            "https://web.dev/blog/post-1?hl=en",
            title,
            new Uri("https://web.dev/blog/post-1?hl=en"),
            excerpt,
            "en",
            BaseTime.AddHours(-2),
            contentHash,
            observedAt);

    private static MeterListener CreateMeterListener(FeedMetricsProbe probe)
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
            probe.Record(instrument.Name, measurement));
        listener.Start();
        return listener;
    }

    private sealed class FeedMetricsProbe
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

    /// <summary>Holds effects the way a unit of work does until the test commits or rolls back.</summary>
    private sealed class DeferredAfterCommit : IAfterCommit
    {
        private readonly List<Action> _pending = [];

        public void Run(Action effect) => _pending.Add(effect);

        public void Commit()
        {
            foreach (var effect in _pending)
            {
                effect();
            }

            _pending.Clear();
        }

        public void RollBack() => _pending.Clear();
    }

    private sealed class AdjustableTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class InMemoryFeedStore : IFeedStore
    {
        public Dictionary<Guid, FeedSourceSummary> Sources { get; } = [];
        public Dictionary<(Guid SourceId, string ExternalId), FeedItem> Items { get; } = [];

        public Task<FeedSourceSummary?> FindSourceByIdAsync(Guid sourceId, CancellationToken cancellationToken) =>
            Task.FromResult(Sources.TryGetValue(sourceId, out var source) ? source : null);

        public Task SaveSourceAsync(FeedSourceSummary source, CancellationToken cancellationToken)
        {
            Sources[source.Id] = source;
            return Task.CompletedTask;
        }

        public Task<FeedItem?> FindItemByExternalIdAsync(Guid sourceId, string externalId, CancellationToken cancellationToken) =>
            Task.FromResult(Items.TryGetValue((sourceId, externalId), out var item) ? item : null);

        public Task SaveItemAsync(FeedItem item, CancellationToken cancellationToken)
        {
            Items[(item.SourceId, item.ExternalId)] = item;
            return Task.CompletedTask;
        }
    }
}
