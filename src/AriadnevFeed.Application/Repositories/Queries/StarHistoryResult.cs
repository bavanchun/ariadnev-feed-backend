namespace AriadnevFeed.Application.Repositories.Queries;

/// <summary><see cref="History"/> is set exactly when <see cref="Outcome"/> is <see cref="StarHistoryOutcome.Found"/>.</summary>
public sealed record StarHistoryResult(StarHistoryOutcome Outcome, StarHistoryView? History)
{
    public static StarHistoryResult NotFound { get; } = new(StarHistoryOutcome.NotFound, null);

    public static StarHistoryResult WindowOutOfRange { get; } = new(StarHistoryOutcome.WindowOutOfRange, null);

    public static StarHistoryResult Found(StarHistoryView history) => new(StarHistoryOutcome.Found, history);
}
