using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace AriadnevFeed.Tests.GitHubStandIn;

public sealed class GitHubStandInState
{
    private readonly ConcurrentDictionary<string, IssuedCode> _codes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, GitHubStandInUser> _tokens = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string?> _requestedScopes = new();

    public string? ExpectedClientId { get; set; }

    public string? ExpectedClientSecret { get; set; }

    public GitHubStandInUser CurrentUser { get; set; } = GitHubStandInUser.DefaultDevelopmentMember;

    /// <summary>
    /// Ask who signs in instead of signing in <see cref="CurrentUser"/> straight away: the
    /// authorize page offers the development member and the development admin.
    /// </summary>
    public bool OfferAdmin { get; set; }

    public IReadOnlyList<string?> RequestedScopes => _requestedScopes.ToArray();

    internal void RecordScope(string? scope) => _requestedScopes.Enqueue(scope);

    internal string IssueCode(string clientId, string redirectUri, GitHubStandInUser user)
    {
        var code = CreateOpaqueToken();
        _codes[code] = new IssuedCode(clientId, redirectUri, user);
        return code;
    }

    internal bool TryRedeemCode(string code, string clientId, string? redirectUri, out GitHubStandInUser? user)
    {
        user = null;
        if (!_codes.TryRemove(code, out var issued))
        {
            return false;
        }

        if (!string.Equals(issued.ClientId, clientId, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(redirectUri) &&
            !string.Equals(issued.RedirectUri, redirectUri, StringComparison.Ordinal))
        {
            return false;
        }

        user = issued.User;
        return true;
    }

    internal string IssueAccessToken(GitHubStandInUser user)
    {
        var token = CreateOpaqueToken();
        _tokens[token] = user;
        return token;
    }

    internal bool TryGetUser(string token, out GitHubStandInUser? user) =>
        _tokens.TryGetValue(token, out user);

    private static string CreateOpaqueToken() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(24));

    private sealed record IssuedCode(string ClientId, string RedirectUri, GitHubStandInUser User);
}
