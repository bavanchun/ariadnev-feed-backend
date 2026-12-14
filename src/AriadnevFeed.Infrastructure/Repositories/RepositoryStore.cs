using AriadnevFeed.Application.Repositories;
using AriadnevFeed.Domain.Repositories;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AriadnevFeed.Infrastructure.Repositories;

/// <summary>Writes run in the caller's unit of work.</summary>
internal sealed class RepositoryStore(RepositoriesDbContext database) : IRepositoryStore
{
    private static readonly string Active = RepositoryState.Active.ToKey();
    private static readonly string Paused = RepositoryState.Paused.ToKey();
    private static readonly string Excluded = RepositoryState.Excluded.ToKey();
    private static readonly string Gone = RepositoryState.Gone.ToKey();
    private static readonly Dictionary<string, RepositoryState> States =
        Enum.GetValues<RepositoryState>().ToDictionary(state => state.ToKey(), StringComparer.Ordinal);

    public Task LockAdmissionAsync(CancellationToken cancellationToken) =>
        database.Database.ExecuteSqlRawAsync(
            "SELECT pg_advisory_xact_lock(hashtext('repositories.admission'))",
            cancellationToken);

    public Task<int> CountActiveAsync(CancellationToken cancellationToken) =>
        database.Repositories.CountAsync(row => row.State == Active, cancellationToken);

    public Task<int> CountPlacesTakenAsync(DateTimeOffset goneSince, CancellationToken cancellationToken)
    {
        var since = goneSince.ToUniversalTime();
        return database.Repositories.CountAsync(
            row => row.State == Active || (row.State == Gone && row.StateChangedAt >= since),
            cancellationToken);
    }

    public async Task<IReadOnlyDictionary<string, int>> CountByStateAsync(CancellationToken cancellationToken) =>
        await database.Repositories
            .GroupBy(row => row.State)
            .Select(group => new { group.Key, Count = group.Count() })
            .ToDictionaryAsync(group => group.Key, group => group.Count, StringComparer.Ordinal, cancellationToken)
            .ConfigureAwait(false);

    public async Task<IReadOnlySet<string>> FindTrackedNodeIdsAsync(
        IReadOnlyList<string> nodeIds,
        CancellationToken cancellationToken) =>
        await database.Repositories
            .Where(row => nodeIds.Contains(row.GitHubNodeId))
            .Select(row => row.GitHubNodeId)
            .ToHashSetAsync(StringComparer.Ordinal, cancellationToken)
            .ConfigureAwait(false);

    public async Task<IReadOnlyDictionary<string, TrackedReference>> FindTrackedAsync(
        IReadOnlyList<string> nodeIds,
        CancellationToken cancellationToken)
    {
        var rows = await database.Repositories
            .Where(row => nodeIds.Contains(row.GitHubNodeId))
            .Select(row => new { row.GitHubNodeId, row.Id, row.State, row.Stars })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return rows.ToDictionary(
            row => row.GitHubNodeId,
            row => new TrackedReference(row.Id, States[row.State], row.Stars),
            StringComparer.Ordinal);
    }

    public async Task<IReadOnlySet<string>> FindKnownNamesAsync(
        IReadOnlyList<string> nameKeys,
        CancellationToken cancellationToken) =>
        await database.Repositories
            .Where(row => nameKeys.Contains(row.FullNameKey) && (row.State == Active || row.State == Gone))
            .Select(row => row.FullNameKey)
            .Union(database.Aliases
                .Where(alias => nameKeys.Contains(alias.FullNameKey) && database.Repositories.Any(row =>
                    row.Id == alias.RepositoryId && (row.State == Active || row.State == Gone)))
                .Select(alias => alias.FullNameKey))
            .ToHashSetAsync(StringComparer.Ordinal, cancellationToken)
            .ConfigureAwait(false);

    public async Task AddAsync(TrackedRepository repository, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        var metadata = repository.Metadata;
        await ClaimNameAsync(repository.Id, metadata.FullName.Key, cancellationToken).ConfigureAwait(false);
        var entry = database.Repositories.Add(new RepositoryRecord
        {
            Id = repository.Id,
            GitHubNodeId = repository.GitHubNodeId,
            Owner = metadata.FullName.Owner,
            Name = metadata.FullName.Name,
            FullNameKey = metadata.FullName.Key,
            Description = metadata.Description,
            PrimaryLanguage = metadata.PrimaryLanguage,
            Topics = [.. metadata.Topics],
            LicenceSpdx = metadata.LicenceSpdx,
            Homepage = metadata.Homepage,
            IsFork = metadata.IsFork,
            IsArchived = metadata.IsArchived,
            Stars = metadata.Stars,
            Forks = metadata.Forks,
            GitHubCreatedAt = metadata.GitHubCreatedAt.ToUniversalTime(),
            FirstTrackedOn = repository.FirstTrackedOn,
            State = repository.State.ToKey(),
            StateChangedAt = repository.StateChangedAt,
            DiscoveredVia = repository.DiscoveredVia.ToKey(),
        });
        await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        entry.State = EntityState.Detached;
    }

    public async Task<IReadOnlyList<RepositoryStanding>> ListStandingsAsync(
        DateOnly trackedBy,
        DateOnly baselineOnOrBefore,
        DateOnly freshSince,
        CancellationToken cancellationToken) =>
        await database.Database
            .SqlQuery<RepositoryStanding>(
                $"""
                 SELECT r.id AS "Id",
                        r.first_tracked_on AS "FirstTrackedOn",
                        r.stars - baseline.stars AS "Gain",
                        EXISTS (
                            SELECT 1 FROM repositories.ranking_entries e
                            JOIN repositories.ranking_runs n ON n.id = e.run_id
                            WHERE e.repository_id = r.id AND n.as_of >= {baselineOnOrBefore}) AS "Ranked"
                 FROM repositories.repositories r
                 LEFT JOIN LATERAL (
                     SELECT s.stars FROM repositories.star_snapshots s
                     WHERE s.repository_id = r.id AND s.snapshot_date <= {baselineOnOrBefore}
                     ORDER BY s.snapshot_date DESC
                     LIMIT 1) baseline ON true
                 WHERE r.state = {Active} AND r.first_tracked_on <= {trackedBy} AND r.last_snapshot_on >= {freshSince}
                 """)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

    public async Task PauseAsync(IReadOnlyList<Guid> repositoryIds, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (repositoryIds.Count == 0)
        {
            return;
        }

        var changedAt = now.ToUniversalTime();
        await database.Repositories
            .Where(row => repositoryIds.Contains(row.Id) && row.State == Active)
            .ExecuteUpdateAsync(
                row => row.SetProperty(r => r.State, Paused).SetProperty(r => r.StateChangedAt, changedAt),
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task ResumeAsync(IReadOnlyList<Guid> repositoryIds, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (repositoryIds.Count == 0)
        {
            return;
        }

        var changedAt = now.ToUniversalTime();
        await database.Repositories
            .Where(row => repositoryIds.Contains(row.Id) && row.State == Paused)
            .ExecuteUpdateAsync(
                row => row.SetProperty(r => r.State, Active).SetProperty(r => r.StateChangedAt, changedAt),
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SweepTarget>> ListSweepTargetsAsync(
        DateOnly day,
        DateTimeOffset goneSince,
        Guid after,
        int limit,
        CancellationToken cancellationToken)
    {
        var since = goneSince.ToUniversalTime();
        var rows = await database.Repositories
            .FromSql(
                $"""
                 SELECT * FROM repositories.repositories
                 WHERE id > {after}
                   AND (last_snapshot_on IS NULL OR last_snapshot_on < {day})
                   AND (state = {Active} OR (state = {Gone} AND state_changed_at >= {since}))
                 ORDER BY id
                 LIMIT {limit}
                 """)
            .AsNoTracking()
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return
        [
            .. rows.Select(row => new SweepTarget(
                row.Id,
                row.GitHubNodeId,
                RepositoryFullName.TryCreate(row.Owner, row.Name, out var name) ? name : null)),
        ];
    }

    public async Task RecordReadingAsync(
        Guid repositoryId,
        RepositoryMetadata metadata,
        DateOnly day,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        var readAt = now.ToUniversalTime();
        var name = metadata.FullName;
        var formerKey = await database.Repositories
            .Where(row => row.Id == repositoryId)
            .Select(row => row.FullNameKey)
            .SingleAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!string.Equals(formerKey, name.Key, StringComparison.Ordinal))
        {
            await FollowRenameAsync(repositoryId, formerKey, name.Key, readAt, cancellationToken).ConfigureAwait(false);
        }

        string[] topics = [.. metadata.Topics];
        await database.Repositories
            .Where(row => row.Id == repositoryId)
            .ExecuteUpdateAsync(
                row => row
                    .SetProperty(r => r.Owner, name.Owner)
                    .SetProperty(r => r.Name, name.Name)
                    .SetProperty(r => r.FullNameKey, name.Key)
                    .SetProperty(r => r.Description, metadata.Description)
                    .SetProperty(r => r.PrimaryLanguage, metadata.PrimaryLanguage)
                    .SetProperty(r => r.Topics, topics)
                    .SetProperty(r => r.LicenceSpdx, metadata.LicenceSpdx)
                    .SetProperty(r => r.Homepage, metadata.Homepage)
                    .SetProperty(r => r.IsFork, metadata.IsFork)
                    .SetProperty(r => r.IsArchived, metadata.IsArchived)
                    .SetProperty(r => r.Stars, metadata.Stars)
                    .SetProperty(r => r.Forks, metadata.Forks)
                    // A late run for an earlier day must not move this back.
                    .SetProperty(r => r.LastSnapshotOn, r => r.LastSnapshotOn > day ? r.LastSnapshotOn : day)
                    .SetProperty(r => r.StateChangedAt, r => r.State == Gone ? readAt : r.StateChangedAt)
                    .SetProperty(r => r.State, r => r.State == Gone ? Active : r.State),
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task MarkGoneAsync(Guid repositoryId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var changedAt = now.ToUniversalTime();
        await database.Repositories
            .Where(row => row.Id == repositoryId && row.State == Active)
            .ExecuteUpdateAsync(
                row => row.SetProperty(r => r.State, Gone).SetProperty(r => r.StateChangedAt, changedAt),
                cancellationToken)
            .ConfigureAwait(false);
    }

    public Task<int> AddSnapshotsAsync(IReadOnlyList<StarCount> counts, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(counts);
        if (counts.Count == 0)
        {
            return Task.FromResult(0);
        }

        object[] parameters =
        [
            new NpgsqlParameter<Guid[]>("ids", [.. counts.Select(_ => Guid.CreateVersion7())]),
            new NpgsqlParameter<Guid[]>("repositories", [.. counts.Select(count => count.RepositoryId)]),
            new NpgsqlParameter<DateOnly[]>("dates", [.. counts.Select(count => count.Date)]),
            new NpgsqlParameter<DateTimeOffset[]>("captured", [.. counts.Select(count => count.CapturedAt.ToUniversalTime())]),
            new NpgsqlParameter<int[]>("stars", [.. counts.Select(count => count.Stars)]),
            new NpgsqlParameter<int[]>("forks", [.. counts.Select(count => count.Forks)]),
        ];

        return database.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO repositories.star_snapshots (id, repository_id, snapshot_date, captured_at, stars, forks)
            SELECT * FROM unnest(@ids, @repositories, @dates, @captured, @stars, @forks)
            ON CONFLICT (repository_id, snapshot_date) DO NOTHING
            """,
            parameters,
            cancellationToken);
    }

    public async Task<SweepCoverage> ReadCoverageAsync(DateOnly day, CancellationToken cancellationToken)
    {
        var active = await CountActiveAsync(cancellationToken).ConfigureAwait(false);
        var snapshotted = await database.Repositories
            .CountAsync(row => row.State == Active && row.LastSnapshotOn >= day, cancellationToken)
            .ConfigureAwait(false);
        return new SweepCoverage(active, snapshotted);
    }

    public async Task ExcludeAsync(
        IReadOnlyCollection<string> nameKeys,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(nameKeys);
        if (nameKeys.Count == 0)
        {
            return;
        }

        var changedAt = now.ToUniversalTime();
        await database.Repositories
            .Where(row => row.State != Excluded &&
                          (nameKeys.Contains(row.FullNameKey) || database.Aliases.Any(alias =>
                              alias.RepositoryId == row.Id && nameKeys.Contains(alias.FullNameKey))))
            .ExecuteUpdateAsync(
                row => row.SetProperty(r => r.State, Excluded).SetProperty(r => r.StateChangedAt, changedAt),
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task ExcludeByIdAsync(
        IReadOnlyList<Guid> repositoryIds,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (repositoryIds.Count == 0)
        {
            return;
        }

        var changedAt = now.ToUniversalTime();
        await database.Repositories
            .Where(row => repositoryIds.Contains(row.Id) && row.State != Excluded)
            .ExecuteUpdateAsync(
                row => row.SetProperty(r => r.State, Excluded).SetProperty(r => r.StateChangedAt, changedAt),
                cancellationToken)
            .ConfigureAwait(false);
    }

    public Task DeleteSnapshotsOfGoneAsync(DateTimeOffset goneBefore, CancellationToken cancellationToken) =>
        database.StarSnapshots
            .Where(snapshot => database.Repositories.Any(row =>
                row.Id == snapshot.RepositoryId && row.State == Gone && row.StateChangedAt < goneBefore.ToUniversalTime()))
            .ExecuteDeleteAsync(cancellationToken);

    public Task ThinSnapshotsAsync(DateOnly before, DayOfWeek keep, int limit, CancellationToken cancellationToken)
    {
        // PostgreSQL numbers the weekdays of ISO 8601 from Monday as 1 to Sunday as 7.
        var kept = keep == DayOfWeek.Sunday ? 7 : (int)keep;
        return database.Database.ExecuteSqlAsync(
            $"""
             DELETE FROM repositories.star_snapshots
             WHERE (id, snapshot_date) IN (
                 SELECT id, snapshot_date FROM repositories.star_snapshots
                 WHERE snapshot_date < {before} AND EXTRACT(ISODOW FROM snapshot_date) <> {kept}
                 LIMIT {limit})
             """,
            cancellationToken);
    }

    private async Task FollowRenameAsync(
        Guid repositoryId,
        string formerKey,
        string newKey,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await ClaimNameAsync(repositoryId, newKey, cancellationToken).ConfigureAwait(false);

        // A key without a slash is the placeholder left when another repository took the name: nothing to keep.
        if (!formerKey.Contains('/', StringComparison.Ordinal))
        {
            return;
        }

        await database.Database
            .ExecuteSqlAsync(
                $"""
                 INSERT INTO repositories.repository_aliases (id, full_name_key, repository_id, retired_at)
                 VALUES ({Guid.CreateVersion7()}, {formerKey}, {repositoryId}, {now})
                 ON CONFLICT (full_name_key) DO UPDATE
                 SET repository_id = EXCLUDED.repository_id, retired_at = EXCLUDED.retired_at
                 """,
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// GitHub says the name is this repository's now, so no other row or alias may hold it. A row that still
    /// carries it is stale until its own next reading.
    /// </summary>
    private async Task ClaimNameAsync(Guid repositoryId, string nameKey, CancellationToken cancellationToken)
    {
        await database.Database
            .ExecuteSqlAsync(
                $"""
                 UPDATE repositories.repositories SET full_name_key = id::text
                 WHERE full_name_key = {nameKey} AND id <> {repositoryId}
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        await database.Aliases
            .Where(row => row.FullNameKey == nameKey)
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);
    }
}
