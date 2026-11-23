namespace AriadnevFeed.Application.Feed;

public sealed class ListFeedItemsHandler(IFeedItemReader reader) : IQueryHandler<ListFeedItems, FeedItemPage>
{
    public async Task<FeedItemPage> HandleAsync(ListFeedItems query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Limit is < ListFeedItems.MinLimit or > ListFeedItems.MaxLimit)
        {
            throw new ArgumentOutOfRangeException(
                nameof(query),
                query.Limit,
                $"Limit must be between {ListFeedItems.MinLimit} and {ListFeedItems.MaxLimit}.");
        }

        var rows = await reader.ListAsync(query.After, query.Limit + 1, cancellationToken).ConfigureAwait(false);
        if (rows.Count <= query.Limit)
        {
            return new FeedItemPage(rows, Next: null);
        }

        var items = rows.Take(query.Limit).ToArray();
        var last = items[^1];
        return new FeedItemPage(items, new FeedItemPosition(last.ListedAt, last.Id));
    }
}
