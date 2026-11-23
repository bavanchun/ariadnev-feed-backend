namespace AriadnevFeed.Application.Feed;

public interface IFeedItemReader
{
    Task<IReadOnlyList<FeedItemView>> ListAsync(
        FeedItemPosition? after,
        int take,
        CancellationToken cancellationToken);

    Task<FeedItemView?> GetByIdAsync(
        Guid id,
        CancellationToken cancellationToken);
}
