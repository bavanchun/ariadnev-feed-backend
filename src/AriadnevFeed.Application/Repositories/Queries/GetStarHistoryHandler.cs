namespace AriadnevFeed.Application.Repositories.Queries;

public sealed class GetStarHistoryHandler(IRepositoryReader reader) : IQueryHandler<GetStarHistory, StarHistoryResult>
{
    public async Task<StarHistoryResult> HandleAsync(GetStarHistory query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);

        var repository = await reader.FindRepositoryAsync(query.FullName.Key, cancellationToken).ConfigureAwait(false);
        if (repository is null || !PublicRepositories.IsShown(repository.State))
        {
            return StarHistoryResult.NotFound;
        }

        var summary = repository.Summary;
        var newest = summary.LastSnapshotOn ?? repository.TrackedSince;
        if (query.WindowEnd > newest)
        {
            return StarHistoryResult.WindowOutOfRange;
        }

        var to = query.WindowEnd ?? newest;
        var from = to.DayNumber >= GetStarHistory.WindowDays - 1
            ? to.AddDays(1 - GetStarHistory.WindowDays)
            : DateOnly.MinValue;
        var rows = await reader.ListStarHistoryAsync(summary.Id, from, to, cancellationToken).ConfigureAwait(false);

        // A window ending before the tracking day is reachable only while it still holds or precedes a stored count.
        if (to < repository.TrackedSince && rows.Points.Count == 0 && rows.OlderCountOn is null)
        {
            return StarHistoryResult.WindowOutOfRange;
        }

        return StarHistoryResult.Found(
            new StarHistoryView(
                summary.Owner,
                summary.Name,
                from,
                to,
                rows.Points,
                repository.TrackedSince,
                rows.OlderCountOn));
    }
}
