using System.Text.Json;

namespace AriadnevFeed.Tests.GitHubStandIn;

public static class RepositoryFixtures
{
    /// <summary>A node identifier no fixture holds, as a deleted or private repository would answer.</summary>
    public const string MissingNodeId = "R_standin_missing";

    private const string ResourceName = "AriadnevFeed.Tests.GitHubStandIn.Fixtures.repositories.json";

    private static readonly Lazy<StandInRepository[]> Loaded = new(Load);

    public static IReadOnlyList<StandInRepository> All => Loaded.Value;

    public static StandInRepository Renamed => All.Single(repository => repository.PreviousName is not null);

    /// <summary>
    /// Made-up daily star counts for the 40 days before today, oldest first, ending just under the current
    /// count. Each repository grows at its own steady pace, so that rankings over them differ.
    /// </summary>
    public static IReadOnlyList<int> StarSeries(StandInRepository repository)
    {
        ArgumentNullException.ThrowIfNull(repository);
        const int days = 40;
        var pace = 1 + (repository.Forks % 23);
        return [.. Enumerable.Range(0, days).Select(day => Math.Max(repository.Stars - ((days - day) * pace), 0))];
    }

    private static StandInRepository[] Load()
    {
        using var stream = typeof(RepositoryFixtures).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded fixture resource '{ResourceName}' was not found.");
        return JsonSerializer.Deserialize<StandInRepository[]>(stream, JsonSerializerOptions.Web)
            ?? throw new InvalidOperationException($"Embedded fixture resource '{ResourceName}' is empty.");
    }
}
