namespace AriadnevFeed.Application.Identity;

public sealed record LinkGitHubAccount(
    long GitHubId,
    string Login,
    string? Name,
    string? AvatarUrl,
    DateTimeOffset SignedInAt) : ICommand;
