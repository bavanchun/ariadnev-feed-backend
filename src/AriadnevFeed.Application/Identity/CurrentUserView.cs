namespace AriadnevFeed.Application.Identity;

public sealed record CurrentUserView(Guid Id, string DisplayName, string GitHubLogin, string? AvatarUrl);
