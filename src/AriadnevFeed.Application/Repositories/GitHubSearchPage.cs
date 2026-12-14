namespace AriadnevFeed.Application.Repositories;

public sealed record GitHubSearchPage(
    int TotalCount,
    bool IncompleteResults,
    IReadOnlyList<GitHubRepositoryData> Repositories);
