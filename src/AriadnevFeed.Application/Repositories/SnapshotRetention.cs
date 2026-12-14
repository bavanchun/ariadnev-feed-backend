namespace AriadnevFeed.Application.Repositories;

/// <summary>
/// How long star counts are kept: every day for 13 months, then Mondays only. The snapshots of a repository
/// GitHub no longer has are deleted after 30 days.
/// </summary>
public static class SnapshotRetention
{
    public const int DailyMonths = 13;
    public const int GoneDays = 30;
    public const DayOfWeek KeptWeekday = DayOfWeek.Monday;

    /// <summary>The most rows one day's run thins: well above the rows one day adds at the tracking cap.</summary>
    public const int ThinningBatch = 200_000;

    /// <summary>Months that ended before this date are thinned.</summary>
    public static DateOnly ThinningCutoff(DateOnly today)
    {
        var oldest = today.AddMonths(-DailyMonths);
        return new DateOnly(oldest.Year, oldest.Month, 1);
    }
}
