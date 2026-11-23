namespace AriadnevFeed.Application.Feed;

public sealed record FeedItemView(
    Guid Id,
    string Title,
    Uri OriginalUrl,
    string? Excerpt,
    string Language,
    DateTimeOffset? PublishedAt,
    DateTimeOffset ListedAt,
    FeedSourceView Source);
