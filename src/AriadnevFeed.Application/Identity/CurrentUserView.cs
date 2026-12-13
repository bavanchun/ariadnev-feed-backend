namespace AriadnevFeed.Application.Identity;

/// <summary>The signed-in member's profile and the names of the roles the account holds.</summary>
public sealed record CurrentUserView(
    Guid Id,
    string DisplayName,
    string GitHubLogin,
    string? AvatarUrl,
    IReadOnlyList<string> Roles);
