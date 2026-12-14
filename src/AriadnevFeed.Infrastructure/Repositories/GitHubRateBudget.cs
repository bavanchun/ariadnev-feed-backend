using System.Runtime.InteropServices;

namespace AriadnevFeed.Infrastructure.Repositories;

/// <summary>
/// What is known about GitHub's rate limits, and so how long the next request has to wait. GraphQL points
/// and searches are counted by GitHub in separate windows; a secondary limit holds back both.
/// </summary>
public sealed class GitHubRateBudget(TimeProvider timeProvider, int pointReserve)
{
    private static readonly TimeSpan FirstBackoff = TimeSpan.FromSeconds(60);

    private readonly Lock _gate = new();
    private Window? _points;
    private Window? _searches;
    private DateTimeOffset _blockedUntil;

    public void RecordPoints(int cost, int remaining, DateTimeOffset resetAt)
    {
        lock (_gate)
        {
            _points = new Window(Math.Max(cost, 1), remaining, resetAt);
        }
    }

    public void RecordSearches(int remaining, DateTimeOffset resetAt)
    {
        lock (_gate)
        {
            _searches = new Window(1, remaining, resetAt);
        }
    }

    public void BlockFor(TimeSpan delay)
    {
        lock (_gate)
        {
            var until = timeProvider.GetUtcNow() + delay;
            _blockedUntil = until > _blockedUntil ? until : _blockedUntil;
        }
    }

    /// <summary>The wait before a GraphQL request, so that the points left never fall below the reserve.</summary>
    public TimeSpan DelayBeforeQuery()
    {
        lock (_gate)
        {
            return Delay(_points, pointReserve);
        }
    }

    public TimeSpan DelayBeforeSearch()
    {
        lock (_gate)
        {
            return Delay(_searches, 0);
        }
    }

    /// <summary>The wait when GitHub limits a request without saying for how long: 60 seconds, then doubling.</summary>
    public static TimeSpan Backoff(int attempt)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);
        return FirstBackoff * Math.Pow(2, attempt - 1);
    }

    private TimeSpan Delay(Window? window, int reserve)
    {
        var now = timeProvider.GetUtcNow();
        var until = _blockedUntil;
        if (window is { } known && known.Remaining - known.Cost < reserve && known.ResetAt > until)
        {
            until = known.ResetAt;
        }

        return until > now ? until - now : TimeSpan.Zero;
    }

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct Window(int Cost, int Remaining, DateTimeOffset ResetAt);
}
