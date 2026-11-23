using AriadnevFeed.Application.Feed;
using Xunit;

namespace AriadnevFeed.Application.Tests.Feed;

public sealed class ListFeedItemsHandlerTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(51)]
    [InlineData(100)]
    public async Task RejectsLimitOutsideOneToFiftyRange(int invalidLimit)
    {
        var reader = new StubFeedItemReader([]);
        var handler = new ListFeedItemsHandler(reader);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            handler.HandleAsync(new ListFeedItems(After: null, Limit: invalidLimit), TestContext.Current.CancellationToken));

        Assert.Equal(0, reader.ListCalls);
    }

    [Fact]
    public async Task ComputesNextPositionWhenReaderReturnsLimitPlusOneRows()
    {
        var rows = new[]
        {
            CreateView(BaseTime.AddMinutes(-1)),
            CreateView(BaseTime.AddMinutes(-2)),
            CreateView(BaseTime.AddMinutes(-3)),
        };
        var reader = new StubFeedItemReader(rows);
        var handler = new ListFeedItemsHandler(reader);
        var after = new FeedItemPosition(BaseTime, Guid.CreateVersion7(BaseTime));

        var page = await handler.HandleAsync(new ListFeedItems(after, Limit: 2), TestContext.Current.CancellationToken);

        Assert.Equal(1, reader.ListCalls);
        Assert.Equal(after, reader.LastAfter);
        Assert.Equal(3, reader.LastTake);
        Assert.Equal(2, page.Items.Count);
        Assert.Equal(rows[0].Id, page.Items[0].Id);
        Assert.Equal(rows[1].Id, page.Items[1].Id);
        Assert.NotNull(page.Next);
        Assert.Equal(rows[1].ListedAt, page.Next.ListedAt);
        Assert.Equal(rows[1].Id, page.Next.Id);
    }

    [Theory]
    [InlineData(0, 20)]
    [InlineData(2, 5)]
    [InlineData(5, 5)]
    [InlineData(50, 50)]
    public async Task ReturnsNullNextWhenReaderReturnsAtMostLimitRows(int returnedCount, int limit)
    {
        var rows = Enumerable.Range(0, returnedCount)
            .Select(i => CreateView(BaseTime.AddMinutes(-i)))
            .ToArray();
        var reader = new StubFeedItemReader(rows);
        var handler = new ListFeedItemsHandler(reader);

        var page = await handler.HandleAsync(new ListFeedItems(After: null, Limit: limit), TestContext.Current.CancellationToken);

        Assert.Equal(limit + 1, reader.LastTake);
        Assert.Equal(returnedCount, page.Items.Count);
        Assert.Null(page.Next);
    }

    [Fact]
    public async Task GetFeedItemReturnsNullForEmptyIdWithoutQueryingReader()
    {
        var item = CreateView(BaseTime);
        var reader = new StubFeedItemReader([item]);
        var handler = new GetFeedItemHandler(reader);

        var emptyResult = await handler.HandleAsync(new GetFeedItem(Guid.Empty), TestContext.Current.CancellationToken);
        var foundResult = await handler.HandleAsync(new GetFeedItem(item.Id), TestContext.Current.CancellationToken);
        var missingResult = await handler.HandleAsync(new GetFeedItem(Guid.CreateVersion7(BaseTime)), TestContext.Current.CancellationToken);

        Assert.Null(emptyResult);
        Assert.Equal(2, reader.GetByIdCalls);
        Assert.Equal(item, foundResult);
        Assert.Null(missingResult);
    }

    private static FeedItemView CreateView(DateTimeOffset listedAt) =>
        new(
            Guid.CreateVersion7(listedAt),
            "Article Title",
            new Uri("https://example.com/article"),
            "Summary text",
            "en",
            listedAt,
            listedAt,
            new FeedSourceView(
                Guid.CreateVersion7(BaseTime),
                "example-blog",
                "Example Blog",
                new Uri("https://example.com/")));

    private sealed class StubFeedItemReader(IReadOnlyList<FeedItemView> rows) : IFeedItemReader
    {
        public int ListCalls { get; private set; }
        public int GetByIdCalls { get; private set; }
        public FeedItemPosition? LastAfter { get; private set; }
        public int LastTake { get; private set; }

        public Task<IReadOnlyList<FeedItemView>> ListAsync(
            FeedItemPosition? after,
            int take,
            CancellationToken cancellationToken)
        {
            ListCalls++;
            LastAfter = after;
            LastTake = take;
            return Task.FromResult<IReadOnlyList<FeedItemView>>(rows.Take(take).ToArray());
        }

        public Task<FeedItemView?> GetByIdAsync(Guid id, CancellationToken cancellationToken)
        {
            GetByIdCalls++;
            return Task.FromResult(rows.SingleOrDefault(row => row.Id == id));
        }
    }
}
