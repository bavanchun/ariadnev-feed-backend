using AriadnevFeed.Application.Ingestion;
using AriadnevFeed.Domain.Ingestion;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AriadnevFeed.Application.Tests.Ingestion;

public sealed class SyncConfiguredSourcesHandlerTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task UpsertsConfiguredSourcesAndDisablesRemovedSourcesWithoutDeletingThem()
    {
        var store = new InMemoryFeedSourceStore();
        var clock = new FixedTimeProvider(BaseTime);
        var handler = new SyncConfiguredSourcesHandler(store, clock);
        var token = TestContext.Current.CancellationToken;

        var alpha = new ConfiguredSource(
            "alpha-blog", "Alpha Blog",
            new Uri("https://alpha.example.com/feed.xml"), new Uri("https://alpha.example.com/"),
            "en", TimeSpan.FromMinutes(30));
        var beta = new ConfiguredSource(
            "beta-blog", "Beta Blog",
            new Uri("https://beta.example.com/feed.xml"), new Uri("https://beta.example.com/"),
            "vi", TimeSpan.FromMinutes(60));

        await handler.HandleAsync(new SyncConfiguredSources([alpha, beta]), token);

        var afterFirst = await store.ListAllAsync(token);
        Assert.Equal(2, afterFirst.Count);
        Assert.All(afterFirst, source => Assert.True(source.Enabled));
        var alphaId = afterFirst.Single(s => string.Equals(s.Key, "alpha-blog", StringComparison.Ordinal)).Id;

        var alphaUpdated = alpha with { Name = "Alpha Engineering", PollInterval = TimeSpan.FromMinutes(45) };
        await handler.HandleAsync(new SyncConfiguredSources([alphaUpdated]), token);

        var afterSecond = await store.ListAllAsync(token);
        Assert.Equal(2, afterSecond.Count);

        var savedAlpha = afterSecond.Single(s => string.Equals(s.Key, "alpha-blog", StringComparison.Ordinal));
        var savedBeta = afterSecond.Single(s => string.Equals(s.Key, "beta-blog", StringComparison.Ordinal));
        Assert.Equal(alphaId, savedAlpha.Id);
        Assert.Equal("Alpha Engineering", savedAlpha.Name);
        Assert.Equal(TimeSpan.FromMinutes(45), savedAlpha.PollInterval);
        Assert.True(savedAlpha.Enabled);
        Assert.False(savedBeta.Enabled);
    }

    [Fact]
    public async Task RecordFetchFailureAdvancesBackoffWithoutDeletingSource()
    {
        var store = new InMemoryFeedSourceStore();
        var syncHandler = new SyncConfiguredSourcesHandler(store, new FixedTimeProvider(BaseTime));
        var failureHandler = new RecordFetchFailureHandler(store, NullLogger<RecordFetchFailureHandler>.Instance);
        var token = TestContext.Current.CancellationToken;

        await syncHandler.HandleAsync(
            new SyncConfiguredSources([
                new ConfiguredSource(
                    "flaky-feed", "Flaky Feed",
                    new Uri("https://flaky.example.com/feed.xml"), new Uri("https://flaky.example.com/"),
                    "en", TimeSpan.FromMinutes(15)),
            ]),
            token);

        var source = Assert.Single(await store.ListAllAsync(token));
        await failureHandler.HandleAsync(new RecordFetchFailure(source.Id, FetchFailureKind.Timeout, BaseTime), token);

        var reloaded = await store.FindByIdAsync(source.Id, token);
        Assert.NotNull(reloaded);
        Assert.Equal(1, reloaded.ConsecutiveFailures);
        Assert.Equal(BaseTime.AddMinutes(30), reloaded.NextFetchAt);
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class InMemoryFeedSourceStore : IFeedSourceStore
    {
        private readonly Dictionary<Guid, FeedSource> _sources = [];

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
}
