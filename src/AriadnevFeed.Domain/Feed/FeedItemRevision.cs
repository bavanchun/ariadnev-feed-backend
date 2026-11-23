namespace AriadnevFeed.Domain.Feed;

public sealed record FeedItemRevision(
    string Title,
    Uri OriginalUrl,
    string? Excerpt,
    string Language,
    DateTimeOffset? PublishedAt,
    string ContentHash,
    DateTimeOffset ObservedAt);
