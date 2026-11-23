using AriadnevFeed.Domain.Feed;

namespace AriadnevFeed.Application.Feed;

public interface IFeedStore
{
    Task<FeedSourceSummary?> FindSourceByIdAsync(Guid sourceId, CancellationToken cancellationToken);

    Task SaveSourceAsync(FeedSourceSummary source, CancellationToken cancellationToken);

    Task<FeedItem?> FindItemByExternalIdAsync(Guid sourceId, string externalId, CancellationToken cancellationToken);

    Task SaveItemAsync(FeedItem item, CancellationToken cancellationToken);
}
