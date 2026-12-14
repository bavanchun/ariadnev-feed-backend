namespace AriadnevFeed.Application.Repositories;

/// <summary>Admits repositories that names from GH Archive resolved to.</summary>
public sealed record ImportArchiveCandidates(
    IReadOnlyList<GitHubReadOutcome> Resolved,
    AdmissionContext Context) : ICommand;
