using AriadnevFeed.Domain.Ingestion;

namespace AriadnevFeed.Application.Ingestion;

public sealed record ConfiguredSource(
    string Key,
    string Name,
    Uri FeedUrl,
    Uri SiteUrl,
    string Language,
    TimeSpan PollInterval,
    bool Enabled = true,
    bool ExcerptPermitted = true,
    int ExcerptMaxLength = SourceEntry.MaxExcerptLength);
