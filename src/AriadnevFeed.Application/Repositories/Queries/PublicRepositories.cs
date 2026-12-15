using AriadnevFeed.Domain.Repositories;

namespace AriadnevFeed.Application.Repositories.Queries;

/// <summary>
/// Which repositories the public API shows. A gone repository answers as unknown, and an excluded one was
/// removed on purpose, so neither appears in a ranking, a related list or a lookup.
/// </summary>
public static class PublicRepositories
{
    public static bool IsShown(RepositoryState state) => state is RepositoryState.Active or RepositoryState.Paused;

    public static IReadOnlyList<string> ShownStateKeys { get; } =
        [.. Enum.GetValues<RepositoryState>().Where(IsShown).Select(state => state.ToKey())];
}
