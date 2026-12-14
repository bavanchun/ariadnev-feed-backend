namespace AriadnevFeed.Domain.Repositories;

public static class DiscoverySources
{
    public static string ToKey(this DiscoverySource source) => source switch
    {
        DiscoverySource.Search => "search",
        DiscoverySource.Archive => "archive",
        DiscoverySource.Seed => "seed",
        _ => throw new ArgumentOutOfRangeException(nameof(source), source, "Unknown discovery source."),
    };
}
