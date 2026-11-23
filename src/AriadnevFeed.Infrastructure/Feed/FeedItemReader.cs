using AriadnevFeed.Application.Feed;
using Microsoft.EntityFrameworkCore;

namespace AriadnevFeed.Infrastructure.Feed;

internal sealed class FeedItemReader(FeedDbContext database) : IFeedItemReader
{
    public async Task<IReadOnlyList<FeedItemView>> ListAsync(
        FeedItemPosition? after,
        int take,
        CancellationToken cancellationToken)
    {
        var query = BuildListQuery(after, take);
        var rows = await query.ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(MapToView).ToArray();
    }

    public async Task<FeedItemView?> GetByIdAsync(Guid id, CancellationToken cancellationToken)
    {
        var row = await database.Items
            .AsNoTracking()
            .Where(item => item.Id == id)
            .Select(item => new FeedItemProjection(
                item.Id,
                item.Title,
                item.OriginalUrl,
                item.Excerpt,
                item.Language,
                item.PublishedAt,
                item.ListedAt,
                item.SourceId,
                item.Source.Key,
                item.Source.Name,
                item.Source.SiteUrl))
            .SingleOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        return row is null ? null : MapToView(row);
    }

    internal IQueryable<FeedItemProjection> BuildListQuery(FeedItemPosition? after, int take)
    {
        IQueryable<FeedItemRecord> query = database.Items.AsNoTracking();

        if (after is not null)
        {
            var afterListedAt = after.ListedAt.ToUniversalTime();
            var afterId = after.Id;
            query = query.Where(item => EF.Functions.LessThan(
                ValueTuple.Create(item.ListedAt, item.Id),
                ValueTuple.Create(afterListedAt, afterId)));
        }

        return query
            .OrderByDescending(item => item.ListedAt)
            .ThenByDescending(item => item.Id)
            .Take(take)
            .Select(item => new FeedItemProjection(
                item.Id,
                item.Title,
                item.OriginalUrl,
                item.Excerpt,
                item.Language,
                item.PublishedAt,
                item.ListedAt,
                item.SourceId,
                item.Source.Key,
                item.Source.Name,
                item.Source.SiteUrl));
    }

    private static FeedItemView MapToView(FeedItemProjection row) =>
        new(
            row.Id,
            row.Title,
            new Uri(row.OriginalUrl, UriKind.Absolute),
            row.Excerpt,
            row.Language,
            row.PublishedAt,
            row.ListedAt,
            new FeedSourceView(
                row.SourceId,
                row.SourceKey,
                row.SourceName,
                new Uri(row.SourceSiteUrl, UriKind.Absolute)));

    internal sealed record FeedItemProjection(
        Guid Id,
        string Title,
        string OriginalUrl,
        string? Excerpt,
        string Language,
        DateTimeOffset? PublishedAt,
        DateTimeOffset ListedAt,
        Guid SourceId,
        string SourceKey,
        string SourceName,
        string SourceSiteUrl);
}
