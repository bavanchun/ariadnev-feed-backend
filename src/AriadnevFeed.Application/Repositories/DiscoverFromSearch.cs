namespace AriadnevFeed.Application.Repositories;

/// <summary>Admits one page of search results.</summary>
public sealed record DiscoverFromSearch(
    IReadOnlyList<GitHubRepositoryData> Candidates,
    AdmissionContext Context) : ICommand;
