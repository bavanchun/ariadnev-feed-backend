namespace AriadnevFeed.Application.Identity;

public sealed record UserSummary(Guid Id, string DisplayName, string GitHubLogin, string? AvatarUrl);
