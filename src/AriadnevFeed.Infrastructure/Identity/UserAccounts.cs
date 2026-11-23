using AriadnevFeed.Application.Identity;
using AriadnevFeed.Domain.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;

namespace AriadnevFeed.Infrastructure.Identity;

internal sealed partial class UserAccounts(
    UserManager<ApplicationUser> userManager,
    ILogger<UserAccounts> logger) : IUserAccounts
{
    public const string GitHubLoginProvider = "GitHub";

    public async Task LinkGitHubAccountAsync(GitHubAccountProfile profile, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);
        cancellationToken.ThrowIfCancellationRequested();

        var providerKey = profile.AccountId.ProviderKey;
        var existing = await userManager.FindByLoginAsync(GitHubLoginProvider, providerKey).ConfigureAwait(false);
        if (existing is not null)
        {
            existing.DisplayName = profile.DisplayName;
            existing.GitHubLogin = profile.Login;
            existing.AvatarUrl = profile.AvatarUrl;
            existing.LastSignInAt = profile.SignedInAt;

            var updateResult = await userManager.UpdateAsync(existing).ConfigureAwait(false);
            EnsureSucceeded(updateResult, "update user profile");
            LogAccountUpdated(logger, existing.Id);
            return;
        }

        var user = new ApplicationUser
        {
            Id = Guid.CreateVersion7(profile.SignedInAt),
            UserName = $"github_{providerKey}",
            DisplayName = profile.DisplayName,
            GitHubLogin = profile.Login,
            AvatarUrl = profile.AvatarUrl,
            CreatedAt = profile.SignedInAt,
            LastSignInAt = profile.SignedInAt,
        };

        var createResult = await userManager.CreateAsync(user).ConfigureAwait(false);
        EnsureSucceeded(createResult, "create user");

        var loginResult = await userManager.AddLoginAsync(
            user,
            new UserLoginInfo(GitHubLoginProvider, providerKey, GitHubLoginProvider)).ConfigureAwait(false);
        EnsureSucceeded(loginResult, "link external login");

        LogAccountCreated(logger, user.Id);
    }

    public async Task<UserSummary?> FindByGitHubIdAsync(GitHubAccountId accountId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var user = await userManager.FindByLoginAsync(GitHubLoginProvider, accountId.ProviderKey).ConfigureAwait(false);
        return user is null ? null : new UserSummary(user.Id, user.DisplayName, user.GitHubLogin, user.AvatarUrl);
    }

    public async Task<CurrentUserView?> FindCurrentUserAsync(Guid userId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var user = await userManager.FindByIdAsync(userId.ToString("D")).ConfigureAwait(false);
        return user is null ? null : new CurrentUserView(user.Id, user.DisplayName, user.GitHubLogin, user.AvatarUrl);
    }

    private static void EnsureSucceeded(IdentityResult result, string operation)
    {
        if (result.Succeeded)
        {
            return;
        }

        var codes = string.Join(", ", result.Errors.Select(static error => error.Code));
        throw new InvalidOperationException($"Identity failed to {operation}: {codes}.");
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Created linked identity account for user {UserId}")]
    private static partial void LogAccountCreated(ILogger logger, Guid userId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Updated linked identity profile for user {UserId}")]
    private static partial void LogAccountUpdated(ILogger logger, Guid userId);
}
