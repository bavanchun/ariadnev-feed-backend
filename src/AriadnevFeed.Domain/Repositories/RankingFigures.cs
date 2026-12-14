namespace AriadnevFeed.Domain.Repositories;

/// <summary>One eligible repository's star counts at both ends of a window.</summary>
public sealed record RankingFigures(string FullNameKey, int StarsStart, int StarsEnd)
{
    public int Gain => StarsEnd - StarsStart;

    public decimal? GrowthRatio =>
        StarsStart >= RankingRules.MinimumStarsForGrowthRatio ? (decimal)Gain / StarsStart : null;
}
