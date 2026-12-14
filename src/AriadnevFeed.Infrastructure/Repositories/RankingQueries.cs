namespace AriadnevFeed.Infrastructure.Repositories;

public static class RankingQueries
{
    /// <summary>
    /// One window's run and its places in one statement. Both sides of the join name a single snapshot date,
    /// so only the partitions of those two days are read. Eligibility and order are those of
    /// <c>RankingRules</c>; names compare byte by byte, whatever the database collation.
    /// </summary>
    public const string ComputeRun =
        """
        WITH eligible AS (
            SELECT r.id AS repository_id, r.full_name_key, opening.stars AS stars_start, closing.stars AS stars_end,
                   closing.stars - opening.stars AS gain,
                   CASE WHEN opening.stars >= @minimumStarsForRatio
                        THEN (closing.stars - opening.stars)::numeric / opening.stars END AS growth_ratio
            FROM repositories.star_snapshots closing
            JOIN repositories.repositories r ON r.id = closing.repository_id
            LEFT JOIN repositories.star_snapshots baseline
                ON baseline.repository_id = r.id AND baseline.snapshot_date = @baseline
            CROSS JOIN LATERAL (
                SELECT COALESCE(baseline.stars, CASE WHEN r.github_created_at >= @windowStart THEN 0 END) AS stars
            ) opening
            WHERE closing.snapshot_date = @asOf
              AND r.state = ANY(@states)
              AND r.full_name_key <> ALL(@excluded)
              AND closing.stars - opening.stars >= @minimumGain
        ),
        ranked AS (
            SELECT eligible.*, (row_number() OVER (
                ORDER BY gain DESC, growth_ratio DESC NULLS LAST, full_name_key COLLATE "C"))::integer AS rank
            FROM eligible
        ),
        run AS (
            INSERT INTO repositories.ranking_runs (id, period, as_of, baseline_date, eligible_count, computed_at)
            SELECT @runId, @period, @asOf, @baseline, (SELECT count(*) FROM eligible), @computedAt
            RETURNING id, eligible_count
        ),
        entries AS (
            INSERT INTO repositories.ranking_entries
                (id, run_id, rank, repository_id, stars_start, stars_end, gain, growth_ratio, previous_rank)
            SELECT (@entryIds)[ranked.rank], run.id, ranked.rank, ranked.repository_id, ranked.stars_start,
                   ranked.stars_end, ranked.gain, ranked.growth_ratio, previous.rank
            FROM ranked
            CROSS JOIN run
            LEFT JOIN (
                SELECT e.repository_id, e.rank
                FROM repositories.ranking_entries e
                JOIN repositories.ranking_runs p ON p.id = e.run_id
                WHERE p.period = @period AND p.as_of = @previousAsOf
            ) previous ON previous.repository_id = ranked.repository_id
            WHERE ranked.rank <= @depth
        )
        SELECT eligible_count AS "Value" FROM run
        """;
}
