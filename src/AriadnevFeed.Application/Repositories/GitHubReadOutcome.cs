namespace AriadnevFeed.Application.Repositories;

/// <summary>The answer for one requested repository. <see cref="Repository"/> is set when found or renamed.</summary>
public sealed record GitHubReadOutcome(GitHubReadStatus Status, GitHubRepositoryData? Repository)
{
    public static GitHubReadOutcome Missing { get; } = new(GitHubReadStatus.Missing, null);

    public static GitHubReadOutcome Unavailable { get; } = new(GitHubReadStatus.Unavailable, null);
}
