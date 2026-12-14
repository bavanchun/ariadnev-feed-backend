namespace AriadnevFeed.Domain.Repositories;

public static class RankingPeriods
{
    public static string ToKey(this RankingPeriod period) => period switch
    {
        RankingPeriod.Day => "day",
        RankingPeriod.Week => "week",
        RankingPeriod.Month => "month",
        _ => throw new ArgumentOutOfRangeException(nameof(period), period, "Unknown ranking period."),
    };

    /// <summary>Length of the rolling window in UTC days.</summary>
    public static int Days(this RankingPeriod period) => period switch
    {
        RankingPeriod.Day => 1,
        RankingPeriod.Week => 7,
        RankingPeriod.Month => 30,
        _ => throw new ArgumentOutOfRangeException(nameof(period), period, "Unknown ranking period."),
    };
}
