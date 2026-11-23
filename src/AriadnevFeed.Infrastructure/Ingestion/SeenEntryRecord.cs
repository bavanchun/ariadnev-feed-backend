namespace AriadnevFeed.Infrastructure.Ingestion;

internal sealed class SeenEntryRecord
{
    public Guid SourceId { get; set; }
    public string ExternalId { get; set; } = string.Empty;
    public string ContentHash { get; set; } = string.Empty;
    public DateTimeOffset FirstSeenAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
}
