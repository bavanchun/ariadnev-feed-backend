namespace AriadnevFeed.Application.Identity;

public sealed record GetUserByGitHubId(long GitHubId) : IQuery<UserSummary?>;
