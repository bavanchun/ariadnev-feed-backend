namespace AriadnevFeed.Tests.GitHubStandIn;

public sealed record StandInRepository(
    string NodeId,
    string Owner,
    string Name,
    string? Description,
    string? Language,
    IReadOnlyList<string> Topics,
    string? Licence,
    string? Homepage,
    bool Fork,
    bool Archived,
    bool Disabled,
    string? Mirror,
    int Stars,
    int Forks,
    DateTimeOffset CreatedAt,
    string? PreviousName = null)
{
    public string FullName => $"{Owner}/{Name}";

    /// <summary>The name the repository had before it was renamed, or <see langword="null"/>.</summary>
    public string? PreviousFullName => PreviousName is null ? null : $"{Owner}/{PreviousName}";
}
