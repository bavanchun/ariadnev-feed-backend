namespace AriadnevFeed.Domain.Repositories;

public static class RepositoryStates
{
    public static string ToKey(this RepositoryState state) => state switch
    {
        RepositoryState.Active => "active",
        RepositoryState.Paused => "paused",
        RepositoryState.Excluded => "excluded",
        RepositoryState.Gone => "gone",
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, "Unknown repository state."),
    };
}
