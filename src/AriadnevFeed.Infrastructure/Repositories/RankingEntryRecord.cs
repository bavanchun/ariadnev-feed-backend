namespace AriadnevFeed.Infrastructure.Repositories;

internal sealed class RankingEntryRecord
{
    public Guid Id { get; set; }
    public Guid RunId { get; set; }
    public int Rank { get; set; }
    public Guid RepositoryId { get; set; }
    public int StarsStart { get; set; }
    public int StarsEnd { get; set; }
    public int Gain { get; set; }

    /// <summary>Null when the stars at the window start are too few for a percentage to mean anything.</summary>
    public decimal? GrowthRatio { get; set; }

    public int? PreviousRank { get; set; }
}
