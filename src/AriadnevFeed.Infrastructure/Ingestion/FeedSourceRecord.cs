namespace AriadnevFeed.Infrastructure.Ingestion;

internal sealed class FeedSourceRecord
{
    public Guid Id { get; set; }
    public string Key { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string FeedUrl { get; set; } = string.Empty;
    public string SiteUrl { get; set; } = string.Empty;
    public string Language { get; set; } = string.Empty;
    public int PollIntervalSeconds { get; set; }
    public bool Enabled { get; set; }
    public bool ExcerptPermitted { get; set; }
    public int ExcerptMaxLength { get; set; }
    public string? ETag { get; set; }
    public DateTimeOffset? LastModified { get; set; }
    public DateTimeOffset NextFetchAt { get; set; }
    public int ConsecutiveFailures { get; set; }
}
