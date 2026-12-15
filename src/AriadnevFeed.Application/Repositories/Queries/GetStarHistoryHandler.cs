namespace AriadnevFeed.Application.Repositories.Queries;

public sealed class GetStarHistoryHandler(IRepositoryReader reader) : IQueryHandler<GetStarHistory, StarHistoryView?>
{
    public async Task<StarHistoryView?> HandleAsync(GetStarHistory query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);

        var repository = await reader.FindRepositoryAsync(query.FullName.Key, cancellationToken).ConfigureAwait(false);
        if (repository is null || !PublicRepositories.IsShown(repository.State))
        {
            return null;
        }

        var summary = repository.Summary;
        var to = query.WindowEnd ?? summary.LastSnapshotOn ?? repository.TrackedSince;
        var from = to.DayNumber >= GetStarHistory.WindowDays - 1
            ? to.AddDays(1 - GetStarHistory.WindowDays)
            : DateOnly.MinValue;
        var rows = await reader.ListStarHistoryAsync(summary.Id, from, to, cancellationToken).ConfigureAwait(false);
        return new StarHistoryView(
            summary.Owner,
            summary.Name,
            from,
            to,
            rows.Points,
            repository.TrackedSince,
            rows.OlderCountOn);
    }
}
