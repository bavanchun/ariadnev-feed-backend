namespace AriadnevFeed.Application.Feed;

public sealed record FeedSourceView(
    Guid Id,
    string Key,
    string Name,
    Uri SiteUrl);
