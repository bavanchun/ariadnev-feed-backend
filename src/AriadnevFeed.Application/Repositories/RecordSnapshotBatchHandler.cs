using AriadnevFeed.Application.Platform;

namespace AriadnevFeed.Application.Repositories;

public sealed class RecordSnapshotBatchHandler(IRepositoryStore store, IAfterCommit afterCommit)
    : ICommandHandler<RecordSnapshotBatch>
{
    public async Task HandleAsync(RecordSnapshotBatch command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        var counts = new List<StarCount>(command.Readings.Count);
        foreach (var (target, outcome) in command.Readings)
        {
            if (outcome.Repository is { Metadata: var metadata })
            {
                await store
                    .RecordReadingAsync(target.Id, metadata, command.Day, command.CapturedAt, cancellationToken)
                    .ConfigureAwait(false);
                counts.Add(new StarCount(target.Id, command.Day, command.CapturedAt, metadata.Stars, metadata.Forks));
            }
            else if (outcome.Status == GitHubReadStatus.Missing)
            {
                await store.MarkGoneAsync(target.Id, command.CapturedAt, cancellationToken).ConfigureAwait(false);
            }

            // Any other silence says nothing about the repository: it keeps its state and is asked again.
        }

        var written = await store.AddSnapshotsAsync(counts, cancellationToken).ConfigureAwait(false);
        afterCommit.Run(() => RepositoriesTelemetry.SnapshotsWritten.Add(written));
    }
}
