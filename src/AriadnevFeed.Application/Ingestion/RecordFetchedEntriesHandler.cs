using System.Diagnostics;
using AriadnevFeed.Application.Ingestion.Events;
using AriadnevFeed.Application.Platform;
using AriadnevFeed.Domain.Ingestion;

namespace AriadnevFeed.Application.Ingestion;

public sealed class RecordFetchedEntriesHandler(
    IFeedSourceStore sources,
    ISeenEntryStore seenEntries,
    IOutbox outbox) : ICommandHandler<RecordFetchedEntries>
{
    public async Task HandleAsync(RecordFetchedEntries command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Entries is null)
        {
            throw new ArgumentException("Entries cannot be null.", nameof(command));
        }

        var source = await sources.FindByIdAsync(command.SourceId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Feed source '{command.SourceId:D}' was not found.");

        if (command.IsNotModified)
        {
            await HandleNotModifiedAsync(source, command, cancellationToken).ConfigureAwait(false);
            return;
        }

        var discoveredCount = await RecordNewAndChangedEntriesAsync(source, command, cancellationToken).ConfigureAwait(false);

        source.UpdateValidators(command.ETag, command.LastModified);
        source.ScheduleAfterSuccess(command.FetchedAt);
        await sources.SaveAsync(source, cancellationToken).ConfigureAwait(false);

        if (discoveredCount > 0)
        {
            IngestionTelemetry.EntriesDiscovered.Add(discoveredCount);
        }

        Activity.Current?.SetTag(IngestionTelemetry.EntriesDiscoveredAttribute, discoveredCount);
    }

    private async Task HandleNotModifiedAsync(
        FeedSource source,
        RecordFetchedEntries command,
        CancellationToken cancellationToken)
    {
        var nextETag = command.ETag ?? source.ETag;
        var nextLastModified = command.LastModified ?? source.LastModified;
        source.UpdateValidators(nextETag, nextLastModified);
        source.ScheduleAfterSuccess(command.FetchedAt);
        await sources.SaveAsync(source, cancellationToken).ConfigureAwait(false);
        Activity.Current?.SetTag(IngestionTelemetry.EntriesDiscoveredAttribute, 0);
    }

    private async Task<int> RecordNewAndChangedEntriesAsync(
        FeedSource source,
        RecordFetchedEntries command,
        CancellationToken cancellationToken)
    {
        var deduplicated = DeduplicateByExternalId(command.Entries);
        if (deduplicated.Count == 0)
        {
            return 0;
        }

        var externalIds = deduplicated.Select(entry => entry.ExternalId).ToArray();
        var existingSeen = await seenEntries
            .FindBySourceAndExternalIdsAsync(source.Id, externalIds, cancellationToken)
            .ConfigureAwait(false);

        var observedAt = command.FetchedAt.ToUniversalTime();
        var discoveredCount = 0;

        foreach (var entry in deduplicated)
        {
            var hasExisting = existingSeen.TryGetValue(entry.ExternalId, out var prior);
            if (hasExisting && string.Equals(prior!.ContentHash, entry.ContentHash, StringComparison.Ordinal))
            {
                continue;
            }

            var updatedSeen = new SeenEntry(
                source.Id,
                entry.ExternalId,
                entry.ContentHash,
                FirstSeenAt: hasExisting ? prior!.FirstSeenAt : observedAt,
                LastSeenAt: observedAt);

            await seenEntries.UpsertAsync(updatedSeen, cancellationToken).ConfigureAwait(false);
            outbox.Enqueue(new FeedEntryDiscovered(
                source.Id,
                source.Key,
                source.Name,
                source.SiteUrl,
                entry.ExternalId,
                entry.Title,
                entry.OriginalUrl,
                entry.Excerpt,
                entry.Language,
                entry.PublishedAt,
                entry.ContentHash,
                observedAt));
            discoveredCount++;
        }

        return discoveredCount;
    }

    private static List<SourceEntry> DeduplicateByExternalId(IReadOnlyList<SourceEntry> entries)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var unique = new List<SourceEntry>(entries.Count);
        foreach (var entry in entries)
        {
            if (seen.Add(entry.ExternalId))
            {
                unique.Add(entry);
            }
        }

        return unique;
    }
}
