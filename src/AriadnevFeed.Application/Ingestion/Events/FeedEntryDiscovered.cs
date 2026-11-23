using AriadnevFeed.Application.Platform;

namespace AriadnevFeed.Application.Ingestion.Events;

public sealed record FeedEntryDiscovered(
    Guid SourceId,
    string SourceKey,
    string SourceName,
    Uri SourceSiteUrl,
    string ExternalId,
    string Title,
    Uri OriginalUrl,
    string? Excerpt,
    string Language,
    DateTimeOffset? PublishedAt,
    string ContentHash,
    DateTimeOffset ObservedAt) : IIntegrationEvent
{
    public static string Name => "ingestion.feed-entry-discovered.v1";
}
