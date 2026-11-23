using AriadnevFeed.Domain.Ingestion;

namespace AriadnevFeed.Infrastructure.Ingestion;

public sealed class ConfiguredFeedSourceOptions
{
    public string Key { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string FeedUrl { get; set; } = string.Empty;
    public string SiteUrl { get; set; } = string.Empty;
    public string Language { get; set; } = string.Empty;
    public int PollIntervalMinutes { get; set; } = 60;
    public bool Enabled { get; set; } = true;
    public string? ApprovedOn { get; set; }
    public string? Licence { get; set; }
    public string? TermsUrl { get; set; }
    public bool ExcerptPermitted { get; set; } = true;
    public int ExcerptMaxLength { get; set; } = SourceEntry.MaxExcerptLength;
}
