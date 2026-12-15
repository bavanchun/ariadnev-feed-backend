namespace AriadnevFeed.Application.Repositories.Queries;

/// <summary>Attaches recent growth to many repositories with one read of their daily counts.</summary>
internal static class RepositorySummaries
{
    public static async Task<IReadOnlyDictionary<Guid, RecentStars>> ReadRecentAsync(
        IRepositoryReader reader,
        IReadOnlyList<RepositorySummaryRow> rows,
        CancellationToken cancellationToken)
    {
        StarsWindow[] windows =
        [
            .. rows
                .Where(row => row.LastSnapshotOn is not null)
                .DistinctBy(row => row.Id)
                .Select(row => new StarsWindow(
                    row.Id,
                    RecentStars.FirstDayRead(row.LastSnapshotOn!.Value),
                    row.LastSnapshotOn.Value)),
        ];
        IReadOnlyList<DailyStars> counts = windows.Length == 0
            ? []
            : await reader.ListDailyStarsAsync(windows, cancellationToken).ConfigureAwait(false);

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
