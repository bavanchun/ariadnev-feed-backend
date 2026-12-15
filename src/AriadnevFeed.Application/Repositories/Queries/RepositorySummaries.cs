namespace AriadnevFeed.Application.Repositories.Queries;

/// <summary>Attaches recent growth to many repositories with one read of their daily counts.</summary>
internal static class RepositorySummaries
{
    public static async Task<IReadOnlyDictionary<Guid, RecentStars>> ReadRecentAsync(
        IRepositoryReader reader,
        IReadOnlyList<RepositorySummaryRow> rows,
        CancellationToken cancellationToken)
    {
        var ends = rows.Where(row => row.LastSnapshotOn is not null).Select(row => row.LastSnapshotOn!.Value).ToArray();
        IReadOnlyList<DailyStars> counts = [];
        if (ends.Length > 0)
        {
            counts = await reader
                .ListDailyStarsAsync(
                    [.. rows.Where(row => row.LastSnapshotOn is not null).Select(row => row.Id).Distinct()],
                    RecentStars.FirstDayRead(ends.Min()),
                    ends.Max(),
                    cancellationToken)
                .ConfigureAwait(false);
        }

        var byRepository = counts.ToLookup(count => count.RepositoryId);
        var recent = new Dictionary<Guid, RecentStars>();
        foreach (var row in rows)
        {
            recent[row.Id] = RecentStars.From(row.LastSnapshotOn, row.GitHubCreatedAt, byRepository[row.Id]);
        }

        return recent;
    }

    public static async Task<IReadOnlyDictionary<Guid, RepositorySummaryView>> BuildAsync(
        IRepositoryReader reader,
        IReadOnlyList<RepositorySummaryRow> rows,
        CancellationToken cancellationToken)
    {
        var recent = await ReadRecentAsync(reader, rows, cancellationToken).ConfigureAwait(false);
        return rows.ToDictionary(row => row.Id, row => recent[row.Id].ToSummary(row));
    }
}
