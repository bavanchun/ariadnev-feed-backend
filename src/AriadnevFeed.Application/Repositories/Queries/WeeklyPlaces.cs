namespace AriadnevFeed.Application.Repositories.Queries;

/// <summary>A repository's places in the published week rankings, read from the latest one back.</summary>
public static class WeeklyPlaces
{
    /// <summary>The place in the latest published week ranking, or null when it was not among the stored rows.</summary>
    public static WeeklyRankView? Current(IReadOnlyList<WeeklyPlace> places)
    {
        ArgumentNullException.ThrowIfNull(places);
        var latest = places.Count == 0 ? null : places.MaxBy(place => place.AsOf);
        return latest?.Rank is { } rank ? new WeeklyRankView(rank, latest.PreviousRank, latest.EligibleCount) : null;
    }

    /// <summary>
    /// The place on each of the <paramref name="days"/> days ending on the latest published week ranking, oldest
    /// first; null on a day without a ranking or without a place in it.
    /// </summary>
    public static IReadOnlyList<int?> History(IReadOnlyList<WeeklyPlace> places, int days)
    {
        ArgumentNullException.ThrowIfNull(places);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(days);
        var history = new int?[days];
        if (places.Count == 0)
        {
            return history;
        }

        var latest = places.Max(place => place.AsOf);
        foreach (var place in places)
        {
            var index = place.AsOf.DayNumber - latest.DayNumber + days - 1;
            if (index >= 0)
            {
                history[index] = place.Rank;
            }
        }

        return history;
    }
}
