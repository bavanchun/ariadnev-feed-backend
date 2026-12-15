using AriadnevFeed.Domain.Repositories;

namespace AriadnevFeed.Application.Repositories.Queries;

/// <summary>
/// The figures drawn from one repository's daily star counts up to its latest one. A starting count is the stored
/// count of that day, or zero when GitHub created the repository after that day began, as in the rankings;
/// otherwise it is unknown and the figure is null. Nothing is interpolated.
/// </summary>
public sealed class RecentStars
{
    public const int TrendDays = 90;
    public const int NetChangeDays = 30;

    private readonly Dictionary<DateOnly, DailyStars> _byDate;
    private readonly DateTimeOffset _gitHubCreatedAt;

    private RecentStars(DateOnly? endsOn, Dictionary<DateOnly, DailyStars> byDate, DateTimeOffset gitHubCreatedAt)
    {
        EndsOn = endsOn;
        _byDate = byDate;
        _gitHubCreatedAt = gitHubCreatedAt;
    }

    /// <summary>The day of the latest count, or null before the first one.</summary>
    public DateOnly? EndsOn { get; }

    /// <summary>When the latest count was read, or null before the first one.</summary>
    public DateTimeOffset? LatestCapturedAt =>
        EndsOn is { } end && _byDate.TryGetValue(end, out var latest) ? latest.CapturedAt : null;

    /// <summary>
    /// The first day whose count the figures ending on <paramref name="endsOn"/> use: the trend's first day, which
    /// is older than the start of every gain and net change.
    /// </summary>
    public static DateOnly FirstDayRead(DateOnly endsOn) => endsOn.AddDays(1 - TrendDays);

    public static RecentStars From(
        DateOnly? endsOn,
        DateTimeOffset gitHubCreatedAt,
        IEnumerable<DailyStars> counts)
    {
        ArgumentNullException.ThrowIfNull(counts);
        var byDate = new Dictionary<DateOnly, DailyStars>();
        if (endsOn is { } end)
        {
            var first = FirstDayRead(end);
            foreach (var count in counts)
            {
                if (count.Date >= first && count.Date <= end)
                {
                    byDate[count.Date] = count;
                }
            }
        }

        return new RecentStars(endsOn, byDate, gitHubCreatedAt);
    }

    public IReadOnlyList<int?>? Trend() =>
        EndsOn is { } end ? Series(end, TrendDays, day => Count(day)) : null;

    public StarGains Gains() =>
        EndsOn is { } end && Count(end) is { } latest
            ? new StarGains(
                Gain(latest, end, RankingPeriod.Day),
                Gain(latest, end, RankingPeriod.Week),
                Gain(latest, end, RankingPeriod.Month))
            : StarGains.None;

    /// <summary>
    /// The net change of each of the <see cref="NetChangeDays"/> days ending on <paramref name="endsOn"/>, oldest
    /// first; null where either count is unknown.
    /// </summary>
    public IReadOnlyList<int?> DailyNetChange(DateOnly endsOn) =>
        Series(endsOn, NetChangeDays, day => Count(day) - Starting(day.AddDays(-1)));

    public RepositorySummaryView ToSummary(RepositorySummaryRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        return new RepositorySummaryView(
            row.Owner,
            row.Name,
            row.Description,
            row.Language,
            row.Topics,
            row.Stars,
            Gains(),
            Trend(),
            EndsOn);
    }

    private static int?[] Series(DateOnly endsOn, int days, Func<DateOnly, int?> value)
    {
        var series = new int?[days];
        for (var index = 0; index < days; index++)
        {
            series[index] = value(endsOn.AddDays(index - days + 1));
        }

        return series;
    }

    private int? Gain(int latest, DateOnly end, RankingPeriod period) =>
        latest - Starting(RankingRules.BaselineDate(end, period));

    private int? Count(DateOnly day) => _byDate.TryGetValue(day, out var count) ? count.Stars : null;

    private int? Starting(DateOnly day) => RankingRules.StartingStars(Count(day), _gitHubCreatedAt, day);
}
