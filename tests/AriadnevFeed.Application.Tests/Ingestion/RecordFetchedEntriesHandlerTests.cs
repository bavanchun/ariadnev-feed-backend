using AriadnevFeed.Application.Ingestion;
using AriadnevFeed.Application.Ingestion.Events;
using AriadnevFeed.Application.Platform;
using AriadnevFeed.Domain.Ingestion;
using AriadnevFeed.Domain.Platform;
using Xunit;

namespace AriadnevFeed.Application.Tests.Ingestion;

public sealed class RecordFetchedEntriesHandlerTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task EnqueuesOnlyUnseenOrChangedEntriesAndUpdatesValidators()
    {
        var source = CreateSource();
        var sourceStore = new InMemoryFeedSourceStore([source]);
        var seenStore = new InMemorySeenEntryStore();
        var outbox = new RecordingOutbox();
        var handler = new RecordFetchedEntriesHandler(sourceStore, seenStore, outbox);

        var entryA = CreateEntry("a", "Article A", "Summary A");
        var entryB = CreateEntry("b", "Article B", "Summary B");

        await handler.HandleAsync(
            new RecordFetchedEntries(source.Id, [entryA, entryB, entryA], "\"etag-1\"", BaseTime.AddMinutes(-5), BaseTime),
            TestContext.Current.CancellationToken);

        Assert.Equal(2, outbox.Events.Count);
        Assert.All(outbox.Events, evt => Assert.IsType<FeedEntryDiscovered>(evt));
        Assert.Equal(2, seenStore.Count);
        Assert.Equal("\"etag-1\"", source.ETag);
        Assert.Equal(BaseTime.AddHours(1), source.NextFetchAt);

        // Second poll with identical entries enqueues nothing.
        var secondTime = BaseTime.AddHours(1);
        await handler.HandleAsync(
            new RecordFetchedEntries(source.Id, [entryA, entryB], "\"etag-2\"", secondTime, secondTime),
            TestContext.Current.CancellationToken);

        Assert.Equal(2, outbox.Events.Count);

        // Third poll where only entryB changed enqueues one new event.
        var thirdTime = BaseTime.AddHours(2);
        var entryBUpdated = CreateEntry("b", "Article B Revised", "Summary B revised");
        await handler.HandleAsync(
            new RecordFetchedEntries(source.Id, [entryA, entryBUpdated], "\"etag-3\"", thirdTime, thirdTime),
            TestContext.Current.CancellationToken);

        Assert.Equal(3, outbox.Events.Count);
        var discovered = Assert.IsType<FeedEntryDiscovered>(outbox.Events[2]);
        Assert.Equal("b", discovered.ExternalId);
        Assert.Equal("Article B Revised", discovered.Title);
        Assert.Equal(entryBUpdated.ContentHash, discovered.ContentHash);
    }

    [Fact]
    public async Task NotModifiedPreservesValidatorsAndEnqueuesNothing()
    {
        var source = CreateSource();
        source.UpdateValidators("\"etag-initial\"", BaseTime.AddHours(-1));
        var sourceStore = new InMemoryFeedSourceStore([source]);
        var seenStore = new InMemorySeenEntryStore();
        var outbox = new RecordingOutbox();
        var handler = new RecordFetchedEntriesHandler(sourceStore, seenStore, outbox);

        await handler.HandleAsync(
            new RecordFetchedEntries(source.Id, [], ETag: null, LastModified: null, BaseTime, IsNotModified: true),
            TestContext.Current.CancellationToken);

        Assert.Empty(outbox.Events);
        Assert.Equal("\"etag-initial\"", source.ETag);
        Assert.Equal(BaseTime.AddHours(-1), source.LastModified);
        Assert.Equal(BaseTime.AddHours(1), source.NextFetchAt);
    }

    private static FeedSource CreateSource() =>
        FeedSource.Create(
            MessageId.Create(BaseTime),
            "sample-blog",
            "Sample Blog",
            new Uri("https://example.com/feed.xml"),
            new Uri("https://example.com/"),
            "en",
            TimeSpan.FromHours(1),
            BaseTime);

    private static SourceEntry CreateEntry(string id, string title, string excerpt)
    {
        Assert.True(SourceEntry.TryCreate(
            id, title, $"https://example.com/posts/{id}", excerpt, null, "en",
            BaseTime.AddHours(-2), BaseTime, true, 500, out var entry));
        return entry!;
    }

    private sealed class InMemoryFeedSourceStore(IEnumerable<FeedSource> initial) : IFeedSourceStore
    {
        private readonly Dictionary<Guid, FeedSource> _sources = initial.ToDictionary(s => s.Id);

        public Task<IReadOnlyList<FeedSource>> ClaimDueAsync(DateTimeOffset now, int batchSize, TimeSpan leaseDuration, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<FeedSource>>([]);

        public Task<FeedSource?> FindByIdAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult(_sources.GetValueOrDefault(id));

        public Task<IReadOnlyList<FeedSource>> ListAllAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<FeedSource>>(_sources.Values.ToArray());

        public Task SaveAsync(FeedSource source, CancellationToken cancellationToken)
        {
            _sources[source.Id] = source;
            return Task.CompletedTask;
        }
    }

    private sealed class InMemorySeenEntryStore : ISeenEntryStore
    {
        private readonly Dictionary<(Guid, string), SeenEntry> _entries = [];

        public int Count => _entries.Count;

        public Task<IReadOnlyDictionary<string, SeenEntry>> FindBySourceAndExternalIdsAsync(
            Guid sourceId,
            IReadOnlyCollection<string> externalIds,
            CancellationToken cancellationToken)
        {
            var found = new Dictionary<string, SeenEntry>(StringComparer.Ordinal);
            foreach (var id in externalIds)
            {
                if (_entries.TryGetValue((sourceId, id), out var existing))
                {
                    found[id] = existing;
                }
            }

            return Task.FromResult<IReadOnlyDictionary<string, SeenEntry>>(found);
        }

        public Task UpsertAsync(SeenEntry entry, CancellationToken cancellationToken)
        {
            _entries[(entry.SourceId, entry.ExternalId)] = entry;
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingOutbox : IOutbox
    {
        public List<object> Events { get; } = [];

        public void Enqueue<TEvent>(TEvent integrationEvent) where TEvent : IIntegrationEvent =>
            Events.Add(integrationEvent);
    }
}
