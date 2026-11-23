using AriadnevFeed.Domain.Ingestion;

namespace AriadnevFeed.Application.Ingestion;

public interface IFeedParser
{
    ParsedFeed Parse(Stream content, FeedSource source, DateTimeOffset now);
}
