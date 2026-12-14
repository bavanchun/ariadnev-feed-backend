using System.Globalization;

namespace AriadnevFeed.Application.Repositories;

/// <summary>
/// Reads every result of a search. GitHub serves at most 1,000 results per search, so a query that matches
/// more is split into star ranges until each range fits. Ranges are read from the most stars down.
/// </summary>
public static class SearchSlicer
{
    public const int ResultLimit = 1000;
    private const int PageSize = 100;

    /// <summary>Returns how many ranges held more results than GitHub serves and could not be split further.</summary>
    public static async Task<int> ReadAsync(
        IGitHubRepositoryReader reader,
        SearchQuery query,
        Func<IReadOnlyList<GitHubRepositoryData>, Task> onPage,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(onPage);

        var truncated = 0;
        var ranges = new Stack<(int Low, int? High)>();
        ranges.Push((query.MinimumStars, null));
        while (ranges.TryPop(out var range))
        {
            var text = Text(query.Qualifier, range.Low, range.High);
            var first = await reader.SearchAsync(text, 1, cancellationToken).ConfigureAwait(false);
            if (first.TotalCount > ResultLimit && first.Repositories.Count > 0)
            {
                // Results come most stars first, so the first one bounds a range that has no upper end.
                var high = range.High ?? first.Repositories[0].Metadata.Stars;
                if (high > range.Low)
                {
                    var middle = Middle(range.Low, high);
                    ranges.Push((range.Low, middle));
                    ranges.Push((middle + 1, range.High));
                    continue;
                }

                truncated++;
            }

            await onPage(first.Repositories).ConfigureAwait(false);
            var pages = (Math.Min(first.TotalCount, ResultLimit) + PageSize - 1) / PageSize;
            for (var page = 2; page <= pages; page++)
            {
                var next = await reader.SearchAsync(text, page, cancellationToken).ConfigureAwait(false);
                if (next.Repositories.Count == 0)
                {
                    break;
                }

                await onPage(next.Repositories).ConfigureAwait(false);
            }
        }

        return truncated;
    }

    private static string Text(string qualifier, int low, int? high) =>
        high is { } upper
            ? string.Create(CultureInfo.InvariantCulture, $"{qualifier} stars:{low}..{upper}")
            : string.Create(CultureInfo.InvariantCulture, $"{qualifier} stars:>={low}");

    // Star counts thin out quickly as they rise, so the geometric middle halves a range better than the average.
    private static int Middle(int low, int high) =>
        Math.Clamp((int)Math.Sqrt((double)Math.Max(low, 1) * high), low, high - 1);
}
