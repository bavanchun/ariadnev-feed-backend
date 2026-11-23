namespace AriadnevFeed.Application.Ingestion;

public interface ISeenEntryStore
{
    Task<IReadOnlyDictionary<string, SeenEntry>> FindBySourceAndExternalIdsAsync(
        Guid sourceId,
        IReadOnlyCollection<string> externalIds,
        CancellationToken cancellationToken);

    Task UpsertAsync(SeenEntry entry, CancellationToken cancellationToken);
}
