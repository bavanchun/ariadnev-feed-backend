namespace AriadnevFeed.Application.Repositories.Queries;

/// <summary>The <see cref="Take"/> most recent ranking publications, newest first.</summary>
public sealed record GetLatestPublications(int Take) : IQuery<IReadOnlyList<RankingPublicationRow>>
{
    /// <summary>The most a reconnecting client is ever replayed: one week of daily publications.</summary>
    public const int MaxTake = 7;
}
