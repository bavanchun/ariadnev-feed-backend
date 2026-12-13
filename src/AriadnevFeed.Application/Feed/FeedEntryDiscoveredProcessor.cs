using AriadnevFeed.Application.Ingestion.Events;
using AriadnevFeed.Application.Platform;
using AriadnevFeed.Domain.Feed;

namespace AriadnevFeed.Application.Feed;

public sealed class FeedEntryDiscoveredProcessor(
    IFeedStore store,
    IAfterCommit afterCommit,
    TimeProvider clock) : IIntegrationEventProcessor<FeedEntryDiscovered>
{
    public async Task HandleAsync(FeedEntryDiscovered integrationEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);

        var now = clock.GetUtcNow();
        await UpsertSourceAsync(integrationEvent, cancellationToken).ConfigureAwait(false);
        await UpsertItemAsync(integrationEvent, now, cancellationToken).ConfigureAwait(false);
    }

    private async Task UpsertSourceAsync(FeedEntryDiscovered integrationEvent, CancellationToken cancellationToken)
    {
        var source = await store
            .FindSourceByIdAsync(integrationEvent.SourceId, cancellationToken)
            .ConfigureAwait(false);

        if (source is null)
        {
            source = FeedSourceSummary.Create(
                integrationEvent.SourceId,
                integrationEvent.SourceKey,
                integrationEvent.SourceName,
                integrationEvent.SourceSiteUrl,
                integrationEvent.ObservedAt);
            await store.SaveSourceAsync(source, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (source.Update(
            integrationEvent.SourceKey,
            integrationEvent.SourceName,
            integrationEvent.SourceSiteUrl,
            integrationEvent.ObservedAt))
        {
            await store.SaveSourceAsync(source, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task UpsertItemAsync(
        FeedEntryDiscovered integrationEvent,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var existing = await store
            .FindItemByExternalIdAsync(integrationEvent.SourceId, integrationEvent.ExternalId, cancellationToken)
            .ConfigureAwait(false);

        if (existing is null)
        {
            var item = FeedItem.Create(
                Guid.CreateVersion7(now),
                integrationEvent.SourceId,
                integrationEvent.ExternalId,
                integrationEvent.Title,
                integrationEvent.OriginalUrl,
                integrationEvent.Excerpt,
                integrationEvent.Language,
                integrationEvent.PublishedAt,
                integrationEvent.ContentHash,
                integrationEvent.ObservedAt,
                now);
            await store.SaveItemAsync(item, cancellationToken).ConfigureAwait(false);
            afterCommit.Run(static () => FeedTelemetry.ItemsCreated.Add(1));
            return;
        }

        var revision = new FeedItemRevision(
            integrationEvent.Title,
            integrationEvent.OriginalUrl,
            integrationEvent.Excerpt,
            integrationEvent.Language,
            integrationEvent.PublishedAt,
            integrationEvent.ContentHash,
            integrationEvent.ObservedAt);

        if (existing.ApplyRevision(revision, now))
        {
            await store.SaveItemAsync(existing, cancellationToken).ConfigureAwait(false);
            afterCommit.Run(static () => FeedTelemetry.ItemsRevised.Add(1));
            return;
        }

        afterCommit.Run(static () => FeedTelemetry.RevisionsIgnored.Add(1));
    }
}
