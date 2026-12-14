using Microsoft.Extensions.Options;

namespace AriadnevFeed.Infrastructure.Repositories;

/// <summary>What all GitHub clients in a process share: one request in flight at a time, and one view of the limits.</summary>
internal sealed class GitHubRequestGate(TimeProvider timeProvider, IOptions<RepositoriesOptions> options) : IDisposable
{
    public SemaphoreSlim InFlight { get; } = new(1, 1);

    public GitHubRateBudget Budget { get; } = new(timeProvider, options.Value.GitHub.PointReserve);

    public void Dispose() => InFlight.Dispose();
}
