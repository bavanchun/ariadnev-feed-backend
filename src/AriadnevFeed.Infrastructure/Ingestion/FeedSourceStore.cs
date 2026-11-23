using AriadnevFeed.Application.Ingestion;
using AriadnevFeed.Domain.Ingestion;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AriadnevFeed.Infrastructure.Ingestion;

internal sealed class FeedSourceStore(IngestionDbContext database, NpgsqlDataSource dataSource) : IFeedSourceStore
{
    private const string ClaimDueSql = """
        WITH due AS (
            SELECT id
            FROM ingestion.sources
            WHERE enabled AND next_fetch_at <= @now
            ORDER BY next_fetch_at, id
            LIMIT @batchSize
            FOR UPDATE SKIP LOCKED
        )
        UPDATE ingestion.sources AS s
        SET next_fetch_at = @leaseUntil
        FROM due
        WHERE s.id = due.id
        RETURNING s.id,
                  s.key,
                  s.name,
                  s.feed_url,
                  s.site_url,
                  s.language,
                  s.poll_interval_seconds,
                  s.enabled,
                  s.excerpt_permitted,
                  s.excerpt_max_length,
                  s.etag,
                  s.last_modified,
                  s.next_fetch_at,
                  s.consecutive_failures;
        """;

    public async Task<IReadOnlyList<FeedSource>> ClaimDueAsync(
        DateTimeOffset now,
        int batchSize,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        if (batchSize <= 0)
        {
            return [];
        }

        var nowUtc = now.ToUniversalTime();
        var leaseUntil = nowUtc + leaseDuration;
        var claimed = new List<FeedSource>(batchSize);

        var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                await ReadClaimedRowsAsync(connection, transaction, nowUtc, batchSize, leaseUntil, claimed, cancellationToken)
                    .ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        return claimed;
    }

    public async Task<FeedSource?> FindByIdAsync(Guid id, CancellationToken cancellationToken)
    {
        var row = await database.Sources
            .AsNoTracking()
            .SingleOrDefaultAsync(source => source.Id == id, cancellationToken)
            .ConfigureAwait(false);
        return row is null ? null : MapToDomain(row);
    }

    public async Task<IReadOnlyList<FeedSource>> ListAllAsync(CancellationToken cancellationToken)
    {
        var rows = await database.Sources
            .AsNoTracking()
            .OrderBy(source => source.Key)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return rows.Select(MapToDomain).ToArray();
    }

    public async Task SaveAsync(FeedSource source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);

        var existing = await database.Sources
            .FindAsync([source.Id], cancellationToken)
            .ConfigureAwait(false);

        if (existing is null)
        {
            database.Sources.Add(MapToRecord(source));
            return;
        }

        CopyFields(source, existing);
    }

    private static async Task ReadClaimedRowsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        DateTimeOffset nowUtc,
        int batchSize,
        DateTimeOffset leaseUntil,
        List<FeedSource> claimed,
        CancellationToken cancellationToken)
    {
        var command = new NpgsqlCommand(ClaimDueSql, connection, transaction);
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.AddWithValue("now", nowUtc);
            command.Parameters.AddWithValue("batchSize", batchSize);
            command.Parameters.AddWithValue("leaseUntil", leaseUntil);

            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    claimed.Add(ReadClaimedSource(reader));
                }
            }
        }
    }

    private static FeedSource ReadClaimedSource(NpgsqlDataReader reader) =>
        FeedSource.Reconstitute(
            id: reader.GetGuid(0),
            key: reader.GetString(1),
            name: reader.GetString(2),
            feedUrl: new Uri(reader.GetString(3), UriKind.Absolute),
            siteUrl: new Uri(reader.GetString(4), UriKind.Absolute),
            language: reader.GetString(5),
            pollInterval: TimeSpan.FromSeconds(reader.GetInt32(6)),
            enabled: reader.GetBoolean(7),
            excerptPermitted: reader.GetBoolean(8),
            excerptMaxLength: reader.GetInt32(9),
            etag: reader.IsDBNull(10) ? null : reader.GetString(10),
            lastModified: reader.IsDBNull(11) ? null : reader.GetFieldValue<DateTimeOffset>(11),
            nextFetchAt: reader.GetFieldValue<DateTimeOffset>(12),
            consecutiveFailures: reader.GetInt32(13));

    private static FeedSource MapToDomain(FeedSourceRecord row) =>
        FeedSource.Reconstitute(
            row.Id,
            row.Key,
            row.Name,
            new Uri(row.FeedUrl, UriKind.Absolute),
            new Uri(row.SiteUrl, UriKind.Absolute),
            row.Language,
            TimeSpan.FromSeconds(row.PollIntervalSeconds),
            row.Enabled,
            row.ExcerptPermitted,
            row.ExcerptMaxLength,
            row.ETag,
            row.LastModified,
            row.NextFetchAt,
            row.ConsecutiveFailures);

    private static FeedSourceRecord MapToRecord(FeedSource source)
    {
        var record = new FeedSourceRecord { Id = source.Id, Key = source.Key };
        CopyFields(source, record);
        return record;
    }

    private static void CopyFields(FeedSource source, FeedSourceRecord target)
    {
        target.Name = source.Name;
        target.FeedUrl = source.FeedUrl.AbsoluteUri;
        target.SiteUrl = source.SiteUrl.AbsoluteUri;
        target.Language = source.Language;
        target.PollIntervalSeconds = (int)source.PollInterval.TotalSeconds;
        target.Enabled = source.Enabled;
        target.ExcerptPermitted = source.ExcerptPermitted;
        target.ExcerptMaxLength = source.ExcerptMaxLength;
        target.ETag = source.ETag;
        target.LastModified = source.LastModified;
        target.NextFetchAt = source.NextFetchAt;
        target.ConsecutiveFailures = source.ConsecutiveFailures;
    }
}
