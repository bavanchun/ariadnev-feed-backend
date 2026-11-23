namespace AriadnevFeed.Application.Feed;

public sealed record FeedItemPage(
    IReadOnlyList<FeedItemView> Items,
    FeedItemPosition? Next);
