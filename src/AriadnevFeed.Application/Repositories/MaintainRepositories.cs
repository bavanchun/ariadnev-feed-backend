namespace AriadnevFeed.Application.Repositories;

/// <summary>The daily upkeep after the sweep: exclusions, eviction and retention.</summary>
public sealed record MaintainRepositories(
    EvictionRule Eviction,
    IReadOnlySet<string> ExcludedKeys,
    DateTimeOffset Now) : ICommand;
