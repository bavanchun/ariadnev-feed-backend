using AriadnevFeed.Domain.Ingestion;

namespace AriadnevFeed.Application.Ingestion;

public interface IFeedSourceStore
{
    Task<IReadOnlyList<FeedSource>> ClaimDueAsync(
        DateTimeOffset now,
        int batchSize,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken);

    Task<FeedSource?> FindByIdAsync(Guid id, CancellationToken cancellationToken);

    Task<IReadOnlyList<FeedSource>> ListAllAsync(CancellationToken cancellationToken);

    Task SaveAsync(FeedSource source, CancellationToken cancellationToken);
}
