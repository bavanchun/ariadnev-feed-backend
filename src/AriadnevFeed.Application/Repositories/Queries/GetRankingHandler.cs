namespace AriadnevFeed.Application.Repositories.Queries;

public sealed class GetRankingHandler(IRepositoryReader reader) : IQueryHandler<GetRanking, RankingResult>
{
    public async Task<RankingResult> HandleAsync(GetRanking query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Limit is < GetRanking.MinLimit or > GetRanking.MaxLimit)
        {
            throw new ArgumentOutOfRangeException(
                nameof(query),
                query.Limit,
                $"Limit must be between {GetRanking.MinLimit} and {GetRanking.MaxLimit}.");
        }

        var afterRank = query.After?.Rank ?? 0;
        if (afterRank is < 0 or >= GetRanking.ReachableRanks)
        {
            return RankingResult.UnknownPosition;
        }

        var run = await reader
            .FindPublishedRunAsync(query.Period, query.After?.RunId, GetRanking.ReachableRanks, cancellationToken)
            .ConfigureAwait(false);
        if (run is null)
        {
            return query.After is null ? RankingResult.NotPublished : RankingResult.UnknownPosition;
        }

        var languages = await reader
            .ListLanguageGainsAsync(run.RunId, GetRanking.MaxLanguages, cancellationToken)
            .ConfigureAwait(false);
        var rows = await reader
            .ListEntriesAsync(run.RunId, afterRank, GetRanking.ReachableRanks, query.Limit + 1, cancellationToken)
            .ConfigureAwait(false);
        var page = rows.Take(query.Limit).ToArray();
        var summaries = await RepositorySummaries
            .BuildAsync(reader, [.. page.Select(row => row.Repository)], cancellationToken)
            .ConfigureAwait(false);

        var entries = page
            .Select(row => new RankingEntryView(
                row.Rank,
                row.PreviousRank,
                row.Gain,
                row.GrowthRatio,
                row.StarsStart,
                row.StarsEnd,
                summaries[row.Repository.Id]))
            .ToArray();
        var next = rows.Count > query.Limit ? new RankingPosition(run.RunId, page[^1].Rank) : null;
        var ranking = new RankingView(
            run.Period,
            run.AsOf,
            run.BaselineDate,
            run.SnapshotAt,
            run.PublishedAt,
            run.EligibleCount,
            run.TrackedCount,
            languages);
        return RankingResult.Found(new RankingPage(ranking, entries, next));
    }
}
