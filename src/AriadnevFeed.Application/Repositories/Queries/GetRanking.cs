using AriadnevFeed.Domain.Repositories;

namespace AriadnevFeed.Application.Repositories.Queries;

/// <summary>
/// A page of the latest published ranking of <see cref="Period"/>, or of the run <see cref="After"/> names. Only
/// the first <see cref="ReachableRanks"/> places can be read.
/// </summary>
public sealed record GetRanking(RankingPeriod Period, RankingPosition? After, int Limit = GetRanking.DefaultLimit)
    : IQuery<RankingResult>
{
    public const int MinLimit = 1;
    public const int DefaultLimit = 50;
    public const int MaxLimit = 100;
    public const int ReachableRanks = 100;
    public const int MaxLanguages = 8;
}
