#if DEBUG
using AriadnevFeed.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace AriadnevFeed.Api.Identity;

/// <summary>
/// Gives the admin role to a development GitHub account listed in
/// <see cref="IdentityOptions.DevelopmentAdminGitHubIds"/> when it signs in through the local
/// GitHub stand-in, so the admin screens can be tried and checked on a developer's machine. The
/// class exists only in Debug builds and is registered only in the Development environment; the
/// startup guard refuses the setting in a Release build, outside Development, and without the
/// stand-in's user endpoint, and the grant checks the last two again before it writes.
/// </summary>
internal sealed partial class DevelopmentAdminGrant(
    UserManager<ApplicationUser> users,
    RoleManager<IdentityRole<Guid>> roles,
    IOptions<IdentityOptions> options,
    IHostEnvironment environment,
    ILogger<DevelopmentAdminGrant> logger)
{
    public const string AdminRole = "admin";

    public async Task ApplyAsync(long gitHubId, Guid userId, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        if (!environment.IsDevelopment() ||
            string.IsNullOrWhiteSpace(settings.GitHub.UserInformationEndpoint) ||
            !settings.DevelopmentAdminGitHubIds.Contains(gitHubId))
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        await EnsureRoleExistsAsync().ConfigureAwait(false);

        var user = await users.FindByIdAsync(userId.ToString("D")).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The signed-in development account could not be loaded.");
        if (await users.IsInRoleAsync(user, AdminRole).ConfigureAwait(false))
        {
            return;
        }

        EnsureSucceeded(await users.AddToRoleAsync(user, AdminRole).ConfigureAwait(false), "add the admin role");
        LogGranted(logger, userId, gitHubId);
    }

    private async Task EnsureRoleExistsAsync()
    {
        if (await roles.RoleExistsAsync(AdminRole).ConfigureAwait(false))
        {
            return;
        }

        var created = await roles.CreateAsync(new IdentityRole<Guid>(AdminRole) { Id = Guid.CreateVersion7() })
            .ConfigureAwait(false);
        // A second sign-in may have created it in the meantime.
        if (!created.Succeeded && !await roles.RoleExistsAsync(AdminRole).ConfigureAwait(false))
        {
            EnsureSucceeded(created, "create the admin role");
        }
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

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Gave the admin role to development user {UserId} (GitHub stand-in account {GitHubId}); this happens only with the local development sign-in")]
    private static partial void LogGranted(ILogger logger, Guid userId, long gitHubId);
}
#endif
