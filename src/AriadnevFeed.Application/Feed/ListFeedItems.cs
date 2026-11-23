namespace AriadnevFeed.Application.Feed;

public sealed record ListFeedItems(FeedItemPosition? After, int Limit = ListFeedItems.DefaultLimit) : IQuery<FeedItemPage>
{
    public const int MinLimit = 1;
    public const int DefaultLimit = 20;
    public const int MaxLimit = 50;
}
