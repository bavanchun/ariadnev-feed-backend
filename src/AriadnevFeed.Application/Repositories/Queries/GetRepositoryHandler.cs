namespace AriadnevFeed.Application.Repositories.Queries;

public sealed class GetRepositoryHandler(IRepositoryReader reader) : IQueryHandler<GetRepository, RepositoryView?>
{
    public async Task<RepositoryView?> HandleAsync(GetRepository query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);

        var repository = await reader.FindRepositoryAsync(query.FullName.Key, cancellationToken).ConfigureAwait(false);
        if (repository is null || !PublicRepositories.IsShown(repository.State))
        {
            return null;
        }

        var summary = repository.Summary;
        var places = await reader
            .ListWeeklyPlacesAsync(summary.Id, GetRepository.WeeklyRankDays, cancellationToken)
            .ConfigureAwait(false);
        var related = await reader
            .ListRelatedAsync(summary.Id, summary.Topics, summary.Language, GetRepository.MaxRelated, cancellationToken)
            .ConfigureAwait(false);
        var recent = await RepositorySummaries
            .ReadRecentAsync(reader, [summary, .. related], cancellationToken)
            .ConfigureAwait(false);

        var own = recent[summary.Id];
        var snapshotAt = own.LatestCapturedAt;
        var updatedAt = snapshotAt is { } captured && captured > repository.StateChangedAt
            ? captured
            : repository.StateChangedAt;
        return new RepositoryView(
            own.ToSummary(summary),
            repository.Forks,
            repository.Licence,
            repository.Homepage,
            repository.TrackedSince,
            repository.Archived,
            snapshotAt,
            updatedAt,
            WeeklyPlaces.Current(places),
            WeeklyPlaces.History(places, GetRepository.WeeklyRankDays),
            own.EndsOn is { } endsOn ? own.DailyNetChange(endsOn) : new int?[RecentStars.NetChangeDays],
            [.. related.Select(row => recent[row.Id].ToSummary(row))]);
    }
}
