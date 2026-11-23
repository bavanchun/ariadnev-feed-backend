namespace AriadnevFeed.Application.Feed;

public sealed class GetFeedItemHandler(IFeedItemReader reader) : IQueryHandler<GetFeedItem, FeedItemView?>
{
    public Task<FeedItemView?> HandleAsync(GetFeedItem query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Id == Guid.Empty)
        {
            return Task.FromResult<FeedItemView?>(null);
        }

        return reader.GetByIdAsync(query.Id, cancellationToken);
    }
}
