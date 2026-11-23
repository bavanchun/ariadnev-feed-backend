using AriadnevFeed.Domain.Ingestion;

namespace AriadnevFeed.Application.Ingestion;

public sealed record RecordFetchedEntries(
    Guid SourceId,
    IReadOnlyList<SourceEntry> Entries,
    string? ETag,
    DateTimeOffset? LastModified,
    DateTimeOffset FetchedAt,
    bool IsNotModified = false) : ICommand;
