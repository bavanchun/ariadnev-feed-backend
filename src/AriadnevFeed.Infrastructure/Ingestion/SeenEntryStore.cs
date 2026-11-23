using AriadnevFeed.Application.Ingestion;
using Microsoft.EntityFrameworkCore;

namespace AriadnevFeed.Infrastructure.Ingestion;

internal sealed class SeenEntryStore(IngestionDbContext database) : ISeenEntryStore
{
    public async Task<IReadOnlyDictionary<string, SeenEntry>> FindBySourceAndExternalIdsAsync(
        Guid sourceId,
        IReadOnlyCollection<string> externalIds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(externalIds);
        if (externalIds.Count == 0)
        {
            return new Dictionary<string, SeenEntry>(StringComparer.Ordinal);
        }

        var ids = externalIds.ToArray();
        var rows = await database.SeenEntries
            .AsNoTracking()
            .Where(row => row.SourceId == sourceId && ids.Contains(row.ExternalId))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return rows.ToDictionary(
            row => row.ExternalId,
            row => new SeenEntry(row.SourceId, row.ExternalId, row.ContentHash, row.FirstSeenAt, row.LastSeenAt),
            StringComparer.Ordinal);
    }

    public async Task UpsertAsync(SeenEntry entry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var existing = await database.SeenEntries
            .FindAsync([entry.SourceId, entry.ExternalId], cancellationToken)
            .ConfigureAwait(false);

        if (existing is null)
        {
            database.SeenEntries.Add(new SeenEntryRecord
            {
                SourceId = entry.SourceId,
                ExternalId = entry.ExternalId,
                ContentHash = entry.ContentHash,
                FirstSeenAt = entry.FirstSeenAt.ToUniversalTime(),
                LastSeenAt = entry.LastSeenAt.ToUniversalTime(),
            });
            return;
        }

        existing.ContentHash = entry.ContentHash;
        existing.LastSeenAt = entry.LastSeenAt.ToUniversalTime();
    }
}
