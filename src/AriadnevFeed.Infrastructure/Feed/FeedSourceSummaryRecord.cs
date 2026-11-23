namespace AriadnevFeed.Infrastructure.Feed;

internal sealed class FeedSourceSummaryRecord
{
    public Guid Id { get; set; }
    public string Key { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string SiteUrl { get; set; } = string.Empty;
    public DateTimeOffset UpdatedAt { get; set; }
}
