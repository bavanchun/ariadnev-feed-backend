using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace AriadnevFeed.Tests.GitHubStandIn;

public sealed class GitHubStandInState
{
    private readonly ConcurrentDictionary<string, IssuedCode> _codes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, GitHubStandInUser> _tokens = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string?> _requestedScopes = new();
    private readonly ConcurrentQueue<StandInApiRequest> _apiRequests = new();
    private readonly Lock _apiGate = new();
    private int _inFlight;
    private SecondaryLimit? _secondaryLimit;

    public string? ExpectedClientId { get; set; }

    public string? ExpectedClientSecret { get; set; }

    public GitHubStandInUser CurrentUser { get; set; } = GitHubStandInUser.DefaultDevelopmentMember;

    /// <summary>
    /// Ask who signs in instead of signing in <see cref="CurrentUser"/> straight away: the
    /// authorize page offers the development member and the development admin.
    /// </summary>
    public bool OfferAdmin { get; set; }

    /// <summary>The repositories the repository APIs answer from. A test may replace them.</summary>
    public IReadOnlyList<StandInRepository> Repositories { get; set; } = RepositoryFixtures.All;

    /// <summary>Answer every search with no results, as if nothing matched.</summary>
    public bool SearchFindsNothing { get; set; }

    /// <summary>Called as each GraphQL request arrives, before it is answered.</summary>
    public Action? GraphQlRequested { get; set; }

    /// <summary>GH Archive files by name, such as <c>2026-01-31-5.json.gz</c>.</summary>
    public ConcurrentDictionary<string, byte[]> ArchiveFiles { get; } = new(StringComparer.Ordinal);

    public IReadOnlyList<string?> RequestedScopes => _requestedScopes.ToArray();

    /// <summary>The token the repository APIs accept: a development value made up for each run.</summary>
    public string ApiToken { get; set; } = CreateOpaqueToken();

    /// <summary>GraphQL points left before the next query spends one.</summary>
    public int PointsRemaining { get; set; } = 5000;

    public int SearchRemaining { get; set; } = 30;

    public DateTimeOffset RateLimitResetAt { get; set; } = DateTimeOffset.UtcNow.AddHours(1);

    /// <summary>The value of the token expiry header, sent only when set.</summary>
    public string? TokenExpiration { get; set; }

    public TimeSpan ApiResponseDelay { get; set; }

    /// <summary>When set, sent as the body of every accepted GraphQL request in place of the fixtures' answer.</summary>
    public string? GraphQlAnswer { get; set; }

    /// <summary>The most repository API requests that were being served at one moment.</summary>
    public int MostRequestsInFlight { get; private set; }

    public IReadOnlyList<StandInApiRequest> ApiRequests => _apiRequests.ToArray();

    /// <summary>
    /// Refuse the next repository API request with a secondary limit, saying to retry after
    /// <paramref name="retryAfter"/> or, when it is <see langword="null"/>, saying nothing about when.
    /// </summary>
    public void LimitNextRequest(TimeSpan? retryAfter)
    {
        lock (_apiGate)
        {
            _secondaryLimit = new SecondaryLimit(retryAfter);
        }
    }

    internal SecondaryLimit? TakeSecondaryLimit()
    {
        lock (_apiGate)
        {
            var limit = _secondaryLimit;
            _secondaryLimit = null;
            return limit;
        }
    }

    internal int SpendPoint()
    {
        lock (_apiGate)
        {
            PointsRemaining = Math.Max(PointsRemaining - 1, 0);
            return PointsRemaining;
        }
    }

    internal IDisposable EnterApiRequest(HttpRequest request)
    {
        _apiRequests.Enqueue(new StandInApiRequest(
            request.Path + request.QueryString.Value,
            request.Headers.UserAgent.ToString(),
            request.Headers["X-GitHub-Api-Version"].ToString()));
        lock (_apiGate)
        {
            MostRequestsInFlight = Math.Max(MostRequestsInFlight, ++_inFlight);
        }

        return new InFlightRequest(this);
    }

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

    internal sealed record SecondaryLimit(TimeSpan? RetryAfter);

    private sealed record IssuedCode(string ClientId, string RedirectUri, GitHubStandInUser User);

    private sealed class InFlightRequest(GitHubStandInState state) : IDisposable
    {
        public void Dispose()
        {
            lock (state._apiGate)
            {
                state._inFlight--;
            }
        }
    }
}
