namespace AriadnevFeed.Application.Repositories.Queries;

/// <summary><see cref="Page"/> is set exactly when <see cref="Outcome"/> is <see cref="RankingOutcome.Found"/>.</summary>
public sealed record RankingResult(RankingOutcome Outcome, RankingPage? Page)
{
    public static RankingResult NotPublished { get; } = new(RankingOutcome.NotPublished, null);

    public static RankingResult UnknownPosition { get; } = new(RankingOutcome.UnknownPosition, null);

    public static RankingResult Found(RankingPage page) => new(RankingOutcome.Found, page);
}
