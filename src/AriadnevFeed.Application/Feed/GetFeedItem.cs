namespace AriadnevFeed.Application.Feed;

public sealed record GetFeedItem(Guid Id) : IQuery<FeedItemView?>;
