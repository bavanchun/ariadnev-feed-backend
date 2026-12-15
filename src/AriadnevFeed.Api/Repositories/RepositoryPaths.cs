namespace AriadnevFeed.Api.Repositories;

/// <summary>How the mapping addresses repositories and rankings, so it needs no routing of its own.</summary>
public sealed record RepositoryPaths(
    Func<string, string, string> Repository,
    Func<string, string, string> StarHistory,
    Func<string, string> Ranking,
    string RankingTemplate,
    string RepositoryTemplate);
