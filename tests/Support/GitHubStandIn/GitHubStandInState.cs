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

    public IReadOnlyList<string?> RequestedScopes => _requestedScopes.ToArray();

    internal void RecordScope(string? scope) => _requestedScopes.Enqueue(scope);

    internal string IssueCode(string clientId, string redirectUri)
    {
        var code = CreateOpaqueToken();
        _codes[code] = new IssuedCode(clientId, redirectUri);
        return code;
    }

    internal bool TryRedeemCode(string code, string clientId, string? redirectUri)
    {
        if (!_codes.TryRemove(code, out var issued))
        {
            return false;
        }

        if (!string.Equals(issued.ClientId, clientId, StringComparison.Ordinal))
        {
            return false;
        }

        return string.IsNullOrEmpty(redirectUri) ||
            string.Equals(issued.RedirectUri, redirectUri, StringComparison.Ordinal);
    }

    internal string IssueAccessToken()
    {
        var token = CreateOpaqueToken();
        _tokens[token] = CurrentUser;
        return token;
    }

    internal bool TryGetUser(string token, out GitHubStandInUser? user) =>
        _tokens.TryGetValue(token, out user);

    private static string CreateOpaqueToken() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(24));

    private sealed record IssuedCode(string ClientId, string RedirectUri);
}
