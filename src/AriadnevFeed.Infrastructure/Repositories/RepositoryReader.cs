using System.Data.Common;
using AriadnevFeed.Application.Repositories.Queries;
using AriadnevFeed.Domain.Repositories;
using AriadnevFeed.Infrastructure.Persistence;
using Npgsql;

namespace AriadnevFeed.Infrastructure.Repositories;

/// <summary>
/// The public API's reads, one SQL command each. The ranking and snapshot reads go through the unique
/// <c>(run_id, rank)</c>, <c>(repository_id, run_id)</c> and <c>(repository_id, snapshot_date)</c> indexes, and every
/// snapshot read bounds <c>snapshot_date</c> so only the partitions of those days are visited.
/// </summary>
internal sealed class RepositoryReader(ModuleConnection connection) : IRepositoryReader
{
    private const string SummaryColumns =
        "r.id, r.owner, r.name, r.description, r.primary_language, r.topics, r.stars, r.github_created_at, r.last_snapshot_on";

    private const int SummaryColumnCount = 9;

    private const string PublishedRunSql =
        """
        SELECT n.id, n.as_of, n.baseline_date, n.eligible_count, p.published_at,
               (SELECT count(*)::integer FROM repositories.star_snapshots s WHERE s.snapshot_date = n.as_of),
               (SELECT max(s.captured_at)
                FROM repositories.ranking_entries e
                JOIN repositories.star_snapshots s ON s.repository_id = e.repository_id AND s.snapshot_date = n.as_of
                WHERE e.run_id = n.id AND e.rank <= @reachable)
        FROM repositories.ranking_runs n
        JOIN repositories.ranking_publications p ON p.as_of = n.as_of AND n.period = ANY(p.periods)
        WHERE n.period = @period
        """;

    private const string LatestRunSql = PublishedRunSql + "\nORDER BY n.as_of DESC\nLIMIT 1";

    private const string RunByIdSql = PublishedRunSql + "\nAND n.id = @runId";

    private const string LanguagesSql =
        """
        SELECT r.primary_language, sum(e.gain)::bigint AS gain
        FROM repositories.ranking_entries e
        JOIN repositories.repositories r ON r.id = e.repository_id
        WHERE e.run_id = @runId AND r.primary_language IS NOT NULL AND r.state = ANY(@shown)
        GROUP BY r.primary_language
        ORDER BY gain DESC, r.primary_language COLLATE "C"
        LIMIT @take
        """;

    private const string EntriesSql =
        $"""
         SELECT e.rank, e.previous_rank, e.gain, e.growth_ratio, e.stars_start, e.stars_end, {SummaryColumns}
         FROM repositories.ranking_entries e
         JOIN repositories.repositories r ON r.id = e.repository_id
         WHERE e.run_id = @runId AND e.rank > @afterRank AND e.rank <= @lastRank AND r.state = ANY(@shown)
         ORDER BY e.rank
         LIMIT @take
         """;

    private const string DailyStarsSql =
        """
        SELECT w.id, s.snapshot_date, s.stars, s.captured_at
        FROM unnest(@ids, @firstDays, @lastDays) AS w(id, first_day, last_day)
        CROSS JOIN LATERAL (
            SELECT s.snapshot_date, s.stars, s.captured_at
            FROM repositories.star_snapshots s
            WHERE s.repository_id = w.id
              AND s.snapshot_date BETWEEN w.first_day AND w.last_day
              AND s.snapshot_date BETWEEN @from AND @to
            OFFSET 0) s
        """;

    // The current name wins over a former name that another repository once carried.
    private const string RepositorySql =
        $"""
         SELECT {SummaryColumns}, r.state, r.forks, r.licence_spdx, r.homepage, r.first_tracked_on, r.is_archived,
                r.state_changed_at
         FROM (
             SELECT 0 AS precedence, id AS repository_id FROM repositories.repositories WHERE full_name_key = @key
             UNION ALL
             SELECT 1, repository_id FROM repositories.repository_aliases WHERE full_name_key = @key
         ) found
         JOIN repositories.repositories r ON r.id = found.repository_id
         ORDER BY found.precedence
         LIMIT 1
         """;

    private const string WeeklyPlacesSql =
        """
        WITH latest AS (
            SELECT p.as_of FROM repositories.ranking_publications p
            WHERE @period = ANY(p.periods)
            ORDER BY p.as_of DESC
            LIMIT 1
        )
        SELECT n.as_of, e.rank, e.previous_rank, n.eligible_count
        FROM latest
        JOIN repositories.ranking_publications p
            ON p.as_of > latest.as_of - @days AND p.as_of <= latest.as_of AND @period = ANY(p.periods)
        JOIN repositories.ranking_runs n ON n.period = @period AND n.as_of = p.as_of
        LEFT JOIN repositories.ranking_entries e ON e.run_id = n.id AND e.repository_id = @id
        """;

    private const string RelatedSql =
        $"""
         WITH latest AS (
             SELECT n.id FROM repositories.ranking_publications p
             JOIN repositories.ranking_runs n ON n.period = @period AND n.as_of = p.as_of
             WHERE @period = ANY(p.periods)
             ORDER BY p.as_of DESC
             LIMIT 1
         )
         SELECT {SummaryColumns}
         FROM latest
         JOIN repositories.ranking_entries e ON e.run_id = latest.id
         JOIN repositories.repositories r ON r.id = e.repository_id
         WHERE r.id <> @id AND r.state = ANY(@shown)
           AND (r.topics && @topics OR r.primary_language = @language)
         ORDER BY (r.topics && @topics) DESC, e.gain DESC, e.rank
         LIMIT @take
         """;

    private const string StarHistorySql =
        """
        (SELECT s.snapshot_date, s.stars, false AS older
         FROM repositories.star_snapshots s
         WHERE s.repository_id = @id AND s.snapshot_date BETWEEN @from AND @to)
        UNION ALL
        (SELECT s.snapshot_date, s.stars, true
         FROM repositories.star_snapshots s
         WHERE s.repository_id = @id AND s.snapshot_date < @from
         ORDER BY s.snapshot_date DESC
         LIMIT 1)
        """;

    // The unique as_of index serves both the order and the limit.
    private const string LatestPublicationsSql =
        """
        SELECT p.as_of, p.periods, p.published_at
        FROM repositories.ranking_publications p
        ORDER BY p.as_of DESC
        LIMIT @take
        """;

    private static readonly Dictionary<string, RepositoryState> States =
        Enum.GetValues<RepositoryState>().ToDictionary(state => state.ToKey(), StringComparer.Ordinal);

    private static readonly Dictionary<string, RankingPeriod> Periods =
        Enum.GetValues<RankingPeriod>().ToDictionary(period => period.ToKey(), StringComparer.Ordinal);

    private static readonly string[] Shown = [.. PublicRepositories.ShownStateKeys];

    public async Task<RankingRunRow?> FindPublishedRunAsync(
        RankingPeriod period,
        Guid? runId,
        int reachableRanks,
        CancellationToken cancellationToken)
    {
        var command = await CreateAsync(runId is null ? LatestRunSql : RunByIdSql, cancellationToken)
            .ConfigureAwait(false);
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.Add(new NpgsqlParameter<string>("period", period.ToKey()));
            command.Parameters.Add(new NpgsqlParameter<int>("reachable", reachableRanks));
            if (runId is { } id)
            {
                command.Parameters.Add(new NpgsqlParameter<Guid>("runId", id));
            }

            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    return null;
                }

                return new RankingRunRow(
                    reader.GetGuid(0),
                    period,
                    reader.GetFieldValue<DateOnly>(1),
                    reader.GetFieldValue<DateOnly>(2),
                    reader.GetInt32(3),
                    reader.GetInt32(5),
                    reader.GetFieldValue<DateTimeOffset>(4),
                    await reader.IsDBNullAsync(6, cancellationToken).ConfigureAwait(false)
                        ? null
                        : reader.GetFieldValue<DateTimeOffset>(6));
            }
        }
    }

    public async Task<IReadOnlyList<LanguageGain>> ListLanguageGainsAsync(
        Guid runId,
        int take,
        CancellationToken cancellationToken)
    {
        var command = await CreateAsync(LanguagesSql, cancellationToken).ConfigureAwait(false);
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.Add(new NpgsqlParameter<Guid>("runId", runId));
            command.Parameters.Add(new NpgsqlParameter<string[]>("shown", Shown));
            command.Parameters.Add(new NpgsqlParameter<int>("take", take));
            return await ReadAllAsync(
                    command,
                    reader => new LanguageGain(reader.GetString(0), reader.GetInt64(1)),
                    cancellationToken)
                .ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<RankingEntryRow>> ListEntriesAsync(
        Guid runId,
        int afterRank,
        int lastRank,
        int take,
        CancellationToken cancellationToken)
    {
        var command = await CreateAsync(EntriesSql, cancellationToken).ConfigureAwait(false);
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.Add(new NpgsqlParameter<Guid>("runId", runId));
            command.Parameters.Add(new NpgsqlParameter<int>("afterRank", afterRank));
            command.Parameters.Add(new NpgsqlParameter<int>("lastRank", lastRank));
            command.Parameters.Add(new NpgsqlParameter<string[]>("shown", Shown));
            command.Parameters.Add(new NpgsqlParameter<int>("take", take));
            return await ReadAllAsync(
                    command,
                    reader => new RankingEntryRow(
                        reader.GetInt32(0),
                        reader.IsDBNull(1) ? null : reader.GetInt32(1),
                        reader.GetInt32(2),
                        reader.IsDBNull(3) ? null : reader.GetDecimal(3),
                        reader.GetInt32(4),
                        reader.GetInt32(5),
                        ReadSummary(reader, 6)),
                    cancellationToken)
                .ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<DailyStars>> ListDailyStarsAsync(
        IReadOnlyList<StarsWindow> windows,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(windows);
        if (windows.Count == 0)
        {
            return [];
        }

        var command = await CreateAsync(DailyStarsSql, cancellationToken).ConfigureAwait(false);
        await using (command.ConfigureAwait(false))
        {
            // Each repository reads only its own window through the (repository_id, snapshot_date) index, and only the
            // partitions that window touches. OFFSET 0 keeps the subquery from being flattened into a join that may
            // scan the whole span of all windows; the outer bounds let the planner skip partitions outside every one.
            command.Parameters.Add(new NpgsqlParameter<Guid[]>("ids", [.. windows.Select(window => window.RepositoryId)]));
            command.Parameters.Add(new NpgsqlParameter<DateOnly[]>("firstDays", [.. windows.Select(window => window.FirstDay)]));
            command.Parameters.Add(new NpgsqlParameter<DateOnly[]>("lastDays", [.. windows.Select(window => window.LastDay)]));
            command.Parameters.Add(new NpgsqlParameter<DateOnly>("from", windows.Min(window => window.FirstDay)));
            command.Parameters.Add(new NpgsqlParameter<DateOnly>("to", windows.Max(window => window.LastDay)));
            return await ReadAllAsync(
                    command,
                    reader => new DailyStars(
                        reader.GetGuid(0),
                        reader.GetFieldValue<DateOnly>(1),
                        reader.GetInt32(2),
                        reader.GetFieldValue<DateTimeOffset>(3)),
                    cancellationToken)
                .ConfigureAwait(false);
        }
    }

    public async Task<RepositoryRow?> FindRepositoryAsync(string fullNameKey, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fullNameKey);
        var command = await CreateAsync(RepositorySql, cancellationToken).ConfigureAwait(false);
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.Add(new NpgsqlParameter<string>("key", fullNameKey));
            var rows = await ReadAllAsync(
                    command,
                    reader => new RepositoryRow(
                        ReadSummary(reader, 0),
                        ParseState(reader.GetString(SummaryColumnCount)),
                        reader.GetInt32(SummaryColumnCount + 1),
                        reader.IsDBNull(SummaryColumnCount + 2) ? null : reader.GetString(SummaryColumnCount + 2),
                        reader.IsDBNull(SummaryColumnCount + 3) ? null : reader.GetString(SummaryColumnCount + 3),
                        reader.GetFieldValue<DateOnly>(SummaryColumnCount + 4),
                        reader.GetBoolean(SummaryColumnCount + 5),
                        reader.GetFieldValue<DateTimeOffset>(SummaryColumnCount + 6)),
                    cancellationToken)
                .ConfigureAwait(false);
            return rows.Count == 0 ? null : rows[0];
        }
    }

    public async Task<IReadOnlyList<WeeklyPlace>> ListWeeklyPlacesAsync(
        Guid repositoryId,
        int days,
        CancellationToken cancellationToken)
    {
        var command = await CreateAsync(WeeklyPlacesSql, cancellationToken).ConfigureAwait(false);
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.Add(new NpgsqlParameter<string>("period", RankingPeriod.Week.ToKey()));
            command.Parameters.Add(new NpgsqlParameter<int>("days", days));
            command.Parameters.Add(new NpgsqlParameter<Guid>("id", repositoryId));
            return await ReadAllAsync(
                    command,
                    reader => new WeeklyPlace(
                        reader.GetFieldValue<DateOnly>(0),
                        reader.IsDBNull(1) ? null : reader.GetInt32(1),
                        reader.IsDBNull(2) ? null : reader.GetInt32(2),
                        reader.GetInt32(3)),
                    cancellationToken)
                .ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<RepositorySummaryRow>> ListRelatedAsync(
        Guid repositoryId,
        IReadOnlyList<string> topics,
        string? language,
        int take,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(topics);
        var command = await CreateAsync(RelatedSql, cancellationToken).ConfigureAwait(false);
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.Add(new NpgsqlParameter<string>("period", RankingPeriod.Week.ToKey()));
            command.Parameters.Add(new NpgsqlParameter<Guid>("id", repositoryId));
            command.Parameters.Add(new NpgsqlParameter<string[]>("shown", Shown));
            command.Parameters.Add(new NpgsqlParameter<string[]>("topics", [.. topics]));
            command.Parameters.Add(new NpgsqlParameter("language", NpgsqlTypes.NpgsqlDbType.Text)
            {
                Value = (object?)language ?? DBNull.Value,
            });
            command.Parameters.Add(new NpgsqlParameter<int>("take", take));
            return await ReadAllAsync(command, reader => ReadSummary(reader, 0), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    public async Task<StarHistoryRows> ListStarHistoryAsync(
        Guid repositoryId,
        DateOnly firstDay,
        DateOnly lastDay,
        CancellationToken cancellationToken)
    {
        var command = await CreateAsync(StarHistorySql, cancellationToken).ConfigureAwait(false);
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.Add(new NpgsqlParameter<Guid>("id", repositoryId));
            command.Parameters.Add(new NpgsqlParameter<DateOnly>("from", firstDay));
            command.Parameters.Add(new NpgsqlParameter<DateOnly>("to", lastDay));
            var rows = await ReadAllAsync(
                    command,
                    reader => (Point: new StarPoint(reader.GetFieldValue<DateOnly>(0), reader.GetInt32(1)), Older: reader.GetBoolean(2)),
                    cancellationToken)
                .ConfigureAwait(false);
            return new StarHistoryRows(
                [.. rows.Where(row => !row.Older).Select(row => row.Point).OrderBy(point => point.Date)],
                rows.Where(row => row.Older).Select(row => (DateOnly?)row.Point.Date).FirstOrDefault());
        }
    }

    public async Task<IReadOnlyList<RankingPublicationRow>> ListLatestPublicationsAsync(
        int take,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);
        var command = await CreateAsync(LatestPublicationsSql, cancellationToken).ConfigureAwait(false);
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.Add(new NpgsqlParameter<int>("take", take));
            return await ReadAllAsync(
                    command,
                    reader => new RankingPublicationRow(
                        reader.GetFieldValue<DateOnly>(0),
                        ParsePeriods(reader.GetFieldValue<string[]>(1)),
                        reader.GetFieldValue<DateTimeOffset>(2)),
                    cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static RepositorySummaryRow ReadSummary(DbDataReader reader, int first) =>
        new(
            reader.GetGuid(first),
            reader.GetString(first + 1),
            reader.GetString(first + 2),
            reader.IsDBNull(first + 3) ? null : reader.GetString(first + 3),
            reader.IsDBNull(first + 4) ? null : reader.GetString(first + 4),
            reader.GetFieldValue<string[]>(first + 5),
            reader.GetInt32(first + 6),
            reader.GetFieldValue<DateTimeOffset>(first + 7),
            reader.IsDBNull(first + 8) ? null : reader.GetFieldValue<DateOnly>(first + 8));

    private static RepositoryState ParseState(string key) =>
        States.TryGetValue(key, out var state)
            ? state
            : throw new InvalidOperationException($"Unknown repository state '{key}' in the repositories table.");

    private static RankingPeriod[] ParsePeriods(string[] keys) =>
    [
        .. keys.Select(key => Periods.TryGetValue(key, out var period)
                ? period
                : throw new InvalidOperationException($"Unknown ranking period '{key}' in the ranking publications table."))
            .Distinct()
            .Order(),
    ];

    private static async Task<IReadOnlyList<T>> ReadAllAsync<T>(
        NpgsqlCommand command,
        Func<DbDataReader, T> read,
        CancellationToken cancellationToken)
    {
        var rows = new List<T>();
        var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(read(reader));
            }
        }

        return rows;
    }

    private async Task<NpgsqlCommand> CreateAsync(string sql, CancellationToken cancellationToken)
    {
        var open = await connection.GetOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return new NpgsqlCommand(sql, open);
    }
}
