using AriadnevFeed.Application.Feed;
using AriadnevFeed.Domain.Feed;
using Microsoft.EntityFrameworkCore;

namespace AriadnevFeed.Infrastructure.Feed;

internal sealed class FeedStore(FeedDbContext database) : IFeedStore
{
    public async Task<FeedSourceSummary?> FindSourceByIdAsync(Guid sourceId, CancellationToken cancellationToken)
    {
        var row = await database.Sources
            .FindAsync([sourceId], cancellationToken)
            .ConfigureAwait(false);
        return row is null ? null : MapSourceToDomain(row);
    }

    public async Task SaveSourceAsync(FeedSourceSummary source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);

        var existing = await database.Sources
            .FindAsync([source.Id], cancellationToken)
            .ConfigureAwait(false);

        if (existing is null)
        {
            database.Sources.Add(new FeedSourceSummaryRecord
            {
                Id = source.Id,
                Key = source.Key,
                Name = source.Name,
                SiteUrl = source.SiteUrl.AbsoluteUri,
                UpdatedAt = source.UpdatedAt,
            });
            return;
        }

        existing.Key = source.Key;
        existing.Name = source.Name;
        existing.SiteUrl = source.SiteUrl.AbsoluteUri;
        existing.UpdatedAt = source.UpdatedAt;
    }

    public async Task<FeedItem?> FindItemByExternalIdAsync(
        Guid sourceId,
        string externalId,
        CancellationToken cancellationToken)
    {
        var row = await database.Items
            .SingleOrDefaultAsync(
                item => item.SourceId == sourceId && item.ExternalId == externalId,
                cancellationToken)
            .ConfigureAwait(false);
        return row is null ? null : MapItemToDomain(row);
    }

    public async Task SaveItemAsync(FeedItem item, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);

        var existing = await database.Items
            .FindAsync([item.Id], cancellationToken)
            .ConfigureAwait(false);

        if (existing is null)
        {
            database.Items.Add(new FeedItemRecord
            {
                Id = item.Id,
                SourceId = item.SourceId,
                ExternalId = item.ExternalId,
                Title = item.Title,
                OriginalUrl = item.OriginalUrl.AbsoluteUri,
                Excerpt = item.Excerpt,
                Language = item.Language,
                PublishedAt = item.PublishedAt,
                ListedAt = item.ListedAt,
                ContentHash = item.ContentHash,
                ObservedAt = item.ObservedAt,
                CreatedAt = item.CreatedAt,
                UpdatedAt = item.UpdatedAt,
            });
            return;
        }

        existing.Title = item.Title;
        existing.OriginalUrl = item.OriginalUrl.AbsoluteUri;
        existing.Excerpt = item.Excerpt;
        existing.Language = item.Language;
        existing.PublishedAt = item.PublishedAt;
        existing.ContentHash = item.ContentHash;
        existing.ObservedAt = item.ObservedAt;
        existing.UpdatedAt = item.UpdatedAt;
    }

    private static FeedSourceSummary MapSourceToDomain(FeedSourceSummaryRecord row) =>
        FeedSourceSummary.Reconstitute(
            row.Id,
            row.Key,
            row.Name,
            new Uri(row.SiteUrl, UriKind.Absolute),
            row.UpdatedAt);

    private static FeedItem MapItemToDomain(FeedItemRecord row) =>
        FeedItem.Reconstitute(
            row.Id,
            row.SourceId,
            row.ExternalId,
            row.Title,
            new Uri(row.OriginalUrl, UriKind.Absolute),
            row.Excerpt,
            row.Language,
            row.PublishedAt,
            row.ListedAt,
            row.ContentHash,
            row.ObservedAt,
            row.CreatedAt,
            row.UpdatedAt);
}
