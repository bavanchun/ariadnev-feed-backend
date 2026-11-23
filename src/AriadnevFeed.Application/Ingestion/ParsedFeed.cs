using AriadnevFeed.Domain.Ingestion;

namespace AriadnevFeed.Application.Ingestion;

public sealed record ParsedFeed(IReadOnlyList<SourceEntry> Entries, int SkippedCount);
