namespace AriadnevFeed.Application.Ingestion;

public sealed record SeenEntry(
    Guid SourceId,
    string ExternalId,
    string ContentHash,
    DateTimeOffset FirstSeenAt,
    DateTimeOffset LastSeenAt);
