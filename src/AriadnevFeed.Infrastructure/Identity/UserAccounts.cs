using AriadnevFeed.Application.Identity;
using AriadnevFeed.Domain.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace AriadnevFeed.Infrastructure.Identity;

internal sealed partial class UserAccounts(
    UserManager<ApplicationUser> userManager,
    IdentityDbContext database,
    ILogger<UserAccounts> logger) : IUserAccounts
{
    public const string GitHubLoginProvider = "GitHub";

    private const string CreateSavepointName = "link_github_account_create";
    private const int MaxProfileUpdateAttempts = 3;

    public async Task LinkGitHubAccountAsync(GitHubAccountProfile profile, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);
        cancellationToken.ThrowIfCancellationRequested();

        var providerKey = profile.AccountId.ProviderKey;
        var existing = await userManager.FindByLoginAsync(GitHubLoginProvider, providerKey).ConfigureAwait(false);
        if (existing is not null)
        {
            await UpdateExistingProfileAsync(existing, profile, providerKey, cancellationToken).ConfigureAwait(false);
            return;
        }

        var created = await TryCreateWithLoginAsync(profile, providerKey, cancellationToken).ConfigureAwait(false);
        if (created)
        {
            return;
        }

        await ReconcileConcurrentCreationAsync(profile, providerKey, cancellationToken).ConfigureAwait(false);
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
        if (user is null)
        {
            return null;
        }

        var roles = await userManager.GetRolesAsync(user).ConfigureAwait(false);
        return new CurrentUserView(
            user.Id,
            user.DisplayName,
            user.GitHubLogin,
            user.AvatarUrl,
            [.. roles.Order(StringComparer.Ordinal)]);
    }

    private async Task<bool> TryCreateWithLoginAsync(
        GitHubAccountProfile profile,
        string providerKey,
        CancellationToken cancellationToken)
    {
        var user = new ApplicationUser
        {
            Id = Guid.CreateVersion7(profile.SignedInAt),
            UserName = BuildUserName(providerKey),
            DisplayName = profile.DisplayName,
            GitHubLogin = profile.Login,
            AvatarUrl = profile.AvatarUrl,
            CreatedAt = profile.SignedInAt,
            LastSignInAt = profile.SignedInAt,
        };

        var transaction = database.Database.CurrentTransaction;
        if (transaction is not null)
        {
            await transaction.CreateSavepointAsync(CreateSavepointName, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            var createResult = await userManager.CreateAsync(user).ConfigureAwait(false);
            if (!createResult.Succeeded)
            {
                if (IsDuplicateUserName(createResult))
                {
                    await RollbackCreateAttemptAsync(transaction, cancellationToken).ConfigureAwait(false);
                    return false;
                }

                EnsureSucceeded(createResult, "create user");
            }

            var loginResult = await userManager.AddLoginAsync(
                user,
                new UserLoginInfo(GitHubLoginProvider, providerKey, GitHubLoginProvider)).ConfigureAwait(false);
            EnsureSucceeded(loginResult, "link external login");

            if (transaction is not null)
            {
                await transaction.ReleaseSavepointAsync(CreateSavepointName, cancellationToken).ConfigureAwait(false);
            }

            LogAccountCreated(logger, user.Id);
            return true;
        }
        catch (DbUpdateException exception) when (IsUniqueViolation(exception))
        {
            await RollbackCreateAttemptAsync(transaction, cancellationToken).ConfigureAwait(false);
            return false;
        }
    }

    private async Task ReconcileConcurrentCreationAsync(
        GitHubAccountProfile profile,
        string providerKey,
        CancellationToken cancellationToken)
    {
        var existing = await userManager.FindByLoginAsync(GitHubLoginProvider, providerKey).ConfigureAwait(false);
        if (existing is null)
        {
            existing = await userManager.FindByNameAsync(BuildUserName(providerKey)).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Concurrent GitHub account creation did not leave a readable user record.");

            await EnsureGitHubLoginLinkedAsync(existing, providerKey, cancellationToken).ConfigureAwait(false);
        }

        await UpdateExistingProfileAsync(existing, profile, providerKey, cancellationToken).ConfigureAwait(false);
    }

    private async Task EnsureGitHubLoginLinkedAsync(
        ApplicationUser user,
        string providerKey,
        CancellationToken cancellationToken)
    {
        var transaction = database.Database.CurrentTransaction;
        if (transaction is not null)
        {
            await transaction.CreateSavepointAsync(CreateSavepointName, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            var loginResult = await userManager.AddLoginAsync(
                user,
                new UserLoginInfo(GitHubLoginProvider, providerKey, GitHubLoginProvider)).ConfigureAwait(false);
            EnsureSucceeded(loginResult, "link external login");

            if (transaction is not null)
            {
                await transaction.ReleaseSavepointAsync(CreateSavepointName, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (DbUpdateException exception) when (IsUniqueViolation(exception))
        {
            await RollbackCreateAttemptAsync(transaction, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task UpdateExistingProfileAsync(
        ApplicationUser existing,
        GitHubAccountProfile profile,
        string providerKey,
        CancellationToken cancellationToken)
    {
        var candidate = await LockAndReloadUserAsync(existing, cancellationToken).ConfigureAwait(false);
        for (var attempt = 1; attempt <= MaxProfileUpdateAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            candidate.DisplayName = profile.DisplayName;
            candidate.GitHubLogin = profile.Login;
            candidate.AvatarUrl = profile.AvatarUrl;
            if (profile.SignedInAt > candidate.LastSignInAt)
            {
                candidate.LastSignInAt = profile.SignedInAt;
            }

            var updateResult = await userManager.UpdateAsync(candidate).ConfigureAwait(false);
            if (updateResult.Succeeded)
            {
                LogAccountUpdated(logger, candidate.Id);
                return;
            }

            if (!IsConcurrencyFailure(updateResult) || attempt == MaxProfileUpdateAttempts)
            {
                EnsureSucceeded(updateResult, "update user profile");
            }

            database.ChangeTracker.Clear();
            candidate = await userManager.FindByLoginAsync(GitHubLoginProvider, providerKey).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Linked GitHub user could not be reloaded after concurrency conflict.");
        }
    }

    private async Task<ApplicationUser> LockAndReloadUserAsync(
        ApplicationUser existing,
        CancellationToken cancellationToken)
    {
        if (database.Database.CurrentTransaction is null)
        {
            return existing;
        }

        var userId = existing.Id;
        database.ChangeTracker.Clear();
        return await database.Users
            .FromSqlInterpolated($"SELECT * FROM identity.users WHERE \"Id\" = {userId} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException("Linked GitHub user could not be locked for update.");
    }

    private async Task RollbackCreateAttemptAsync(
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? transaction,
        CancellationToken cancellationToken)
    {
        if (transaction is not null)
        {
            await transaction.RollbackToSavepointAsync(CreateSavepointName, cancellationToken).ConfigureAwait(false);
        }

        database.ChangeTracker.Clear();
    }

    private static string BuildUserName(string providerKey) => $"github_{providerKey}";

    private static bool IsDuplicateUserName(IdentityResult result) =>
        result.Errors.Any(static error =>
            string.Equals(error.Code, nameof(IdentityErrorDescriber.DuplicateUserName), StringComparison.Ordinal));

    private static bool IsConcurrencyFailure(IdentityResult result) =>
        result.Errors.Any(static error =>
            string.Equals(error.Code, nameof(IdentityErrorDescriber.ConcurrencyFailure), StringComparison.Ordinal));

    private static bool IsUniqueViolation(DbUpdateException exception)
    {
        for (var current = exception.InnerException; current is not null; current = current.InnerException)
        {
            if (current is PostgresException postgres &&
                string.Equals(postgres.SqlState, PostgresErrorCodes.UniqueViolation, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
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
