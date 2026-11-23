using AriadnevFeed.Domain.Ingestion;

namespace AriadnevFeed.Application.Ingestion;

public interface IFeedFetcher
{
    Task<FeedFetchResult> FetchAsync(FeedSource source, CancellationToken cancellationToken);
}
