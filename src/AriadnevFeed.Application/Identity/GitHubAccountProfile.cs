using AriadnevFeed.Domain.Identity;

namespace AriadnevFeed.Application.Identity;

public sealed record GitHubAccountProfile(
    GitHubAccountId AccountId,
    string Login,
    string DisplayName,
    string? AvatarUrl,
    DateTimeOffset SignedInAt);
