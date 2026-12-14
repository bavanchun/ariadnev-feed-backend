namespace AriadnevFeed.Application.Repositories;

/// <summary>
/// An active repository as eviction sees it. <see cref="Gain"/> is null when no star count is old enough to
/// measure from, and nothing is decided on an unknown gain.
/// </summary>
public sealed class RepositoryStanding
{
    public Guid Id { get; init; }
    public DateOnly FirstTrackedOn { get; init; }
    public int? Gain { get; init; }
    public bool Ranked { get; init; }
}
