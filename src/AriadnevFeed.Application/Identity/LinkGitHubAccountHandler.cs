using AriadnevFeed.Domain.Identity;

namespace AriadnevFeed.Application.Identity;

public sealed class LinkGitHubAccountHandler(IUserAccounts accounts) : ICommandHandler<LinkGitHubAccount>
{
    public const string AllowedAvatarHost = "avatars.githubusercontent.com";
    public const int MaxAvatarUrlLength = 2048;

    public Task HandleAsync(LinkGitHubAccount command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        var accountId = new GitHubAccountId(command.GitHubId);
        var login = command.Login.Trim();
        var displayName = string.IsNullOrWhiteSpace(command.Name) ? login : command.Name.Trim();
        var avatarUrl = SanitizeAvatarUrl(command.AvatarUrl);

        var profile = new GitHubAccountProfile(accountId, login, displayName, avatarUrl, command.SignedInAt);
        return accounts.LinkGitHubAccountAsync(profile, cancellationToken);
    }

    public static string? SanitizeAvatarUrl(string? rawAvatarUrl)
    {
        if (string.IsNullOrWhiteSpace(rawAvatarUrl))
        {
            return null;
        }

        var trimmed = rawAvatarUrl.Trim();
        if (trimmed.Length > MaxAvatarUrlLength)
        {
            return null;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return null;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(uri.Host, AllowedAvatarHost, StringComparison.OrdinalIgnoreCase) ||
            !uri.IsDefaultPort ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            return null;
        }

        return uri.AbsoluteUri;
    }
}
