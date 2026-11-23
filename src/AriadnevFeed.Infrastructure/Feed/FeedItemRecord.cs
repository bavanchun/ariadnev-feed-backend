namespace AriadnevFeed.Infrastructure.Feed;

internal sealed class FeedItemRecord
{
    public Guid Id { get; set; }
    public Guid SourceId { get; set; }
    public string ExternalId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string OriginalUrl { get; set; } = string.Empty;
    public string? Excerpt { get; set; }
    public string Language { get; set; } = string.Empty;
    public DateTimeOffset? PublishedAt { get; set; }
    public DateTimeOffset ListedAt { get; set; }
    public string ContentHash { get; set; } = string.Empty;
    public DateTimeOffset ObservedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public FeedSourceSummaryRecord Source { get; set; } = null!;
}
