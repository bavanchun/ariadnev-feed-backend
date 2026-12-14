namespace AriadnevFeed.Application.Repositories;

public sealed class MaintainRepositoriesHandler(IRepositoryStore store) : ICommandHandler<MaintainRepositories>
{
    public async Task HandleAsync(MaintainRepositories command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var today = DateOnly.FromDateTime(command.Now.UtcDateTime);
        var eviction = command.Eviction;

        await store.ExcludeAsync([.. command.ExcludedKeys], command.Now, cancellationToken).ConfigureAwait(false);

        // Only repositories read today are judged, so an interrupted collection pauses nothing on stale counts.
        var standings = await store
            .ListStandingsAsync(
                today.AddDays(-eviction.PauseAfterDays),
                today.AddDays(-eviction.GainWindowDays),
                today,
                cancellationToken)
            .ConfigureAwait(false);
        await store
            .PauseAsync(
                [.. standings.Where(standing => eviction.ShouldPause(standing, today)).Select(standing => standing.Id)],
                command.Now,
                cancellationToken)
            .ConfigureAwait(false);

        await store
            .DeleteSnapshotsOfGoneAsync(command.Now.AddDays(-SnapshotRetention.GoneDays), cancellationToken)
            .ConfigureAwait(false);
        await store
            .ThinSnapshotsAsync(
                SnapshotRetention.ThinningCutoff(today),
                SnapshotRetention.KeptWeekday,
                SnapshotRetention.ThinningBatch,
                cancellationToken)
            .ConfigureAwait(false);
    }
}
