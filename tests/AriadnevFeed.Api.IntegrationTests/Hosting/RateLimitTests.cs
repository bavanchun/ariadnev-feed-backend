using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using AriadnevFeed.Api.Hypermedia;
using AriadnevFeed.Api.Identity;
using AriadnevFeed.Api.IntegrationTests.Identity;
using AriadnevFeed.Tests.GitHubStandIn;
using AriadnevFeed.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AriadnevFeed.Api.IntegrationTests.Hosting;

public sealed class RateLimitTests(PlatformContainers platform) : IClassFixture<PlatformContainers>
{
    private const string PublicHost = "feed-api.ariadnev.com";

    [Fact]
    public async Task AnonymousRestRequestsEnforceDefaultLimitEmitIetfHeadersAndLeaveHealthExempt()
    {
        var token = TestContext.Current.CancellationToken;
        var extraSettings = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["urls"] = "http://127.0.0.1:0",
            ["ManagementPort"] = "18999",
            ["ManagementHost"] = "127.0.0.1",
        };
        await using var host = RateLimitTestHost.CreateProductionHost(platform, extraSettings);
        using var client = host.CreateClient();

        for (var i = 1; i <= 120; i++)
        {
            using var response = await SendGetAsync(client, "/v1", "198.51.100.10", token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            AssertHeaderSingle(response, "RateLimit-Policy", "\"rest\";q=120;w=60");
            AssertRateLimitHeader(response, "rest", expectedRemaining: 120 - i);
            Assert.False(response.Headers.Contains("Retry-After"));
        }

        using (var rejected = await SendGetAsync(client, "/v1", "198.51.100.10", token))
        {
            await AssertProblem429Async(rejected, "rest", limit: 120, token);
        }

        foreach (var exemptPath in new[] { "/v1/health", "/v1/alive" })
        {
            using var health = await SendGetAsync(client, exemptPath, "198.51.100.10", token);
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
            Assert.False(health.Headers.Contains("RateLimit-Policy"));
            Assert.False(health.Headers.Contains("RateLimit"));
            Assert.False(health.Headers.Contains("Retry-After"));
        }

        using var readinessRequest = new HttpRequestMessage(HttpMethod.Get, "/v1/health/ready");
        readinessRequest.Headers.Host = "localhost:18999";
        readinessRequest.Headers.TryAddWithoutValidation("X-Forwarded-For", "198.51.100.10");
        using var readiness = await client.SendAsync(readinessRequest, token);
        Assert.Equal(HttpStatusCode.OK, readiness.StatusCode);
        Assert.False(readiness.Headers.Contains("RateLimit-Policy"));
        Assert.False(readiness.Headers.Contains("RateLimit"));
        Assert.False(readiness.Headers.Contains("Retry-After"));
    }

    [Fact]
    public async Task AuthenticatedRestTokensUseSeparateSubjectBucketsAndInvalidBearerFallsBackToIp()
    {
        var token = TestContext.Current.CancellationToken;
        var extraSettings = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["RateLimits:Enabled"] = "true",
            ["RateLimits:RestPermitLimit"] = "3",
            ["Hosting:TrustedProxyNetworks:0"] = "127.0.0.1/32",
        };
        await using var host = await RateLimitTestHost.CreateDevelopmentIdentityHostAsync(platform, extraSettings, token);
        using var client = host.CreateClient();
        using var standInHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });

        host.StandIn.State.CurrentUser = new GitHubStandInUser(810001, "ratelimit-user-a", "Rate Limit User A", null);
        var signInA = await OAuthTestHelpers.CompleteSignInFlowAsync(client, standInHttp, host.WebClientSecret, cancellationToken: token);

        host.StandIn.State.CurrentUser = new GitHubStandInUser(810002, "ratelimit-user-b", "Rate Limit User B", null);
        var signInB = await OAuthTestHelpers.CompleteSignInFlowAsync(client, standInHttp, host.WebClientSecret, prompt: "login", cancellationToken: token);

        const string sharedClientIp = "198.51.100.20";
        for (var i = 1; i <= 3; i++)
        {
            using var resA = await SendGetAsync(client, "/v1/me", sharedClientIp, token, signInA.AccessToken);
            Assert.Equal(HttpStatusCode.OK, resA.StatusCode);
            AssertHeaderSingle(resA, "RateLimit-Policy", "\"rest\";q=3;w=60");
            AssertRateLimitHeader(resA, "rest", expectedRemaining: 3 - i);
        }

        using (var rejectedA = await SendGetAsync(client, "/v1/me", sharedClientIp, token, signInA.AccessToken))
        {
            await AssertProblem429Async(rejectedA, "rest", limit: 3, token);
        }

        using (var resB = await SendGetAsync(client, "/v1/me", sharedClientIp, token, signInB.AccessToken))
        {
            Assert.Equal(HttpStatusCode.OK, resB.StatusCode);
            AssertRateLimitHeader(resB, "rest", expectedRemaining: 2);
        }

        for (var i = 1; i <= 3; i++)
        {
            using var badBearer = await SendGetAsync(client, "/v1", sharedClientIp, token, "not-a-valid-token");
            Assert.Equal(HttpStatusCode.OK, badBearer.StatusCode);
            AssertRateLimitHeader(badBearer, "rest", expectedRemaining: 3 - i);
        }

        using var badBearerRejected = await SendGetAsync(client, "/v1", sharedClientIp, token, "not-a-valid-token");
        await AssertProblem429Async(badBearerRejected, "rest", limit: 3, token);
    }

    [Fact]
    public async Task ClientEndpointsIsolateUnauthenticatedIpFloodFromAuthenticatedClientAndKeyUserInfoBySubject()
    {
        var token = TestContext.Current.CancellationToken;
        var extraSettings = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["RateLimits:Enabled"] = "true",
            ["RateLimits:UnauthenticatedClientPermitLimit"] = "30",
            ["RateLimits:AuthenticatedClientPermitLimit"] = "6",
            ["RateLimits:UserInfoPermitLimit"] = "3",
            ["Hosting:TrustedProxyNetworks:0"] = "127.0.0.1/32",
        };
        await using var host = await RateLimitTestHost.CreateDevelopmentIdentityHostAsync(platform, extraSettings, token);
        using var client = host.CreateClient();
        using var standInHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });

        host.StandIn.State.CurrentUser = new GitHubStandInUser(820001, "client-rate-a", "Client Rate A", null);
        var (verifierA, challengeA) = OAuthTestHelpers.CreatePkceS256();
        var codeA = await ObtainCodeAsync(client, standInHttp, challengeA, "198.51.100.31", token);

        host.StandIn.State.CurrentUser = new GitHubStandInUser(820002, "client-rate-b", "Client Rate B", null);
        var signInB = await OAuthTestHelpers.CompleteSignInFlowAsync(client, standInHttp, host.WebClientSecret, prompt: "login", cancellationToken: token);
        const string attackIp = "198.51.100.30";

        await ExhaustUnauthenticatedClientBucketAsync(client, attackIp, token);

        var accessTokenA = await VerifyAuthenticatedClientBucketAsync(
            client,
            attackIp,
            codeA,
            verifierA,
            signInB.RefreshToken!,
            host.WebClientSecret,
            token);
        await VerifyUserInfoSubjectIsolationAsync(client, attackIp, accessTokenA, signInB.AccessToken, token);
    }

    private static async Task ExhaustUnauthenticatedClientBucketAsync(
        HttpClient client,
        string clientIp,
        CancellationToken cancellationToken)
    {
        for (var i = 1; i <= 30; i++)
        {
            using var response = await SendFormPostAsync(
                client,
                "/v1/connect/token",
                clientIp,
                basicClientSecret: i % 2 == 0 ? null : "wrong-client-secret",
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["grant_type"] = "authorization_code",
                    ["code"] = "invalid-code",
                    ["redirect_uri"] = IdentityTestHost.RedirectUri,
                    ["client_id"] = IdentityTestHost.WebClientId,
                },
                cancellationToken).ConfigureAwait(false);
            Assert.NotEqual(HttpStatusCode.TooManyRequests, response.StatusCode);
            AssertHeaderSingle(response, "RateLimit-Policy", "\"oauth-unauthenticated\";q=30;w=60");
            AssertRateLimitHeader(response, "oauth-unauthenticated", expectedRemaining: 30 - i);
        }

        using var rejectedToken = await SendFormPostAsync(
            client,
            "/v1/connect/token",
            clientIp,
            basicClientSecret: "wrong-client-secret",
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["grant_type"] = "authorization_code",
                ["code"] = "invalid-code",
                ["redirect_uri"] = IdentityTestHost.RedirectUri,
                ["client_id"] = IdentityTestHost.WebClientId,
            },
            cancellationToken).ConfigureAwait(false);
        await AssertOAuth429Async(rejectedToken, "oauth-unauthenticated", limit: 30, cancellationToken).ConfigureAwait(false);

        using var rejectedRevoke = await SendFormPostAsync(
            client,
            "/v1/connect/revoke",
            clientIp,
            basicClientSecret: null,
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["token"] = "unauthenticated-revoke-probe",
            },
            cancellationToken).ConfigureAwait(false);
        await AssertOAuth429Async(rejectedRevoke, "oauth-unauthenticated", limit: 30, cancellationToken).ConfigureAwait(false);

        using var rejectedUserInfo = await SendGetAsync(client, "/v1/connect/userinfo", clientIp, cancellationToken, "invalid-bearer")
            .ConfigureAwait(false);
        await AssertOAuth429Async(rejectedUserInfo, "oauth-unauthenticated", limit: 30, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string> VerifyAuthenticatedClientBucketAsync(
        HttpClient client,
        string attackIp,
        string codeA,
        string verifierA,
        string spareRefreshToken,
        string webClientSecret,
        CancellationToken cancellationToken)
    {
        using var codeExchange = await SendFormPostAsync(
            client,
            "/v1/connect/token",
            attackIp,
            webClientSecret,
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["grant_type"] = "authorization_code",
                ["code"] = codeA,
                ["redirect_uri"] = IdentityTestHost.RedirectUri,
                ["code_verifier"] = verifierA,
            },
            cancellationToken).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.OK, codeExchange.StatusCode);
        AssertHeaderSingle(codeExchange, "RateLimit-Policy", "\"oauth-client\";q=6;w=60");
        AssertRateLimitHeader(codeExchange, "oauth-client", expectedRemaining: 4);

        var exchangeBody = await codeExchange.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        using var initialTokens = JsonDocument.Parse(exchangeBody);
        var accessTokenA = initialTokens.RootElement.GetProperty("access_token").GetString()!;
        var currentRefreshToken = initialTokens.RootElement.GetProperty("refresh_token").GetString()!;

        await ExhaustClientWithRefreshTokensAsync(
            client,
            attackIp,
            webClientSecret,
            currentRefreshToken,
            spareRefreshToken,
            cancellationToken).ConfigureAwait(false);
        return accessTokenA;
    }

    private static async Task ExhaustClientWithRefreshTokensAsync(
        HttpClient client,
        string attackIp,
        string webClientSecret,
        string initialRefreshToken,
        string spareRefreshToken,
        CancellationToken cancellationToken)
    {
        var currentRefreshToken = initialRefreshToken;
        for (var remaining = 3; remaining >= 1; remaining--)
        {
            using var refreshResponse = await SendFormPostAsync(
                client,
                "/v1/connect/token",
                attackIp,
                webClientSecret,
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["grant_type"] = "refresh_token",
                    ["refresh_token"] = currentRefreshToken,
                },
                cancellationToken).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.OK, refreshResponse.StatusCode);
            AssertRateLimitHeader(refreshResponse, "oauth-client", expectedRemaining: remaining);
            var refreshBody = await refreshResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var refreshedDoc = JsonDocument.Parse(refreshBody);
            currentRefreshToken = refreshedDoc.RootElement.GetProperty("refresh_token").GetString()!;
        }

        using (var revokeResponse = await SendFormPostAsync(
                   client,
                   "/v1/connect/revoke",
                   attackIp,
                   webClientSecret,
                   new Dictionary<string, string?>(StringComparer.Ordinal)
                   {
                       ["token"] = currentRefreshToken,
                       ["token_type_hint"] = "refresh_token",
                   },
                   cancellationToken).ConfigureAwait(false))
        {
            Assert.Equal(HttpStatusCode.OK, revokeResponse.StatusCode);
            AssertRateLimitHeader(revokeResponse, "oauth-client", expectedRemaining: 0);
        }

        using var clientRejected = await SendFormPostAsync(
            client,
            "/v1/connect/token",
            attackIp,
            webClientSecret,
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = spareRefreshToken,
            },
            cancellationToken).ConfigureAwait(false);
        await AssertOAuth429Async(clientRejected, "oauth-client", limit: 6, cancellationToken).ConfigureAwait(false);
    }

    private static async Task VerifyUserInfoSubjectIsolationAsync(
        HttpClient client,
        string attackIp,
        string accessTokenA,
        string accessTokenB,
        CancellationToken cancellationToken)
    {
        for (var i = 1; i <= 3; i++)
        {
            using var userInfoA = await SendGetAsync(client, "/v1/connect/userinfo", attackIp, cancellationToken, accessTokenA)
                .ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.OK, userInfoA.StatusCode);
            AssertHeaderSingle(userInfoA, "RateLimit-Policy", "\"oauth-userinfo\";q=3;w=60");
            AssertRateLimitHeader(userInfoA, "oauth-userinfo", expectedRemaining: 3 - i);
        }

        using var userInfoARejected = await SendGetAsync(client, "/v1/connect/userinfo", attackIp, cancellationToken, accessTokenA)
            .ConfigureAwait(false);
        await AssertOAuth429Async(userInfoARejected, "oauth-userinfo", limit: 3, cancellationToken).ConfigureAwait(false);

        using var userInfoB = await SendGetAsync(client, "/v1/connect/userinfo", attackIp, cancellationToken, accessTokenB)
            .ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.OK, userInfoB.StatusCode);
        AssertRateLimitHeader(userInfoB, "oauth-userinfo", expectedRemaining: 2);

        var queryPath = "/v1/connect/userinfo?access_token=" + Uri.EscapeDataString(accessTokenB);
        using var queryUserInfoB = await SendGetAsync(client, queryPath, attackIp, cancellationToken)
            .ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.OK, queryUserInfoB.StatusCode);
        AssertHeaderSingle(queryUserInfoB, "RateLimit-Policy", "\"oauth-userinfo\";q=3;w=60");
        AssertRateLimitHeader(queryUserInfoB, "oauth-userinfo", expectedRemaining: 1);
    }

    [Fact]
    public async Task NavigationRoutesLimitPerIpAndReturnProblemDetailsOn21stRequest()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = RateLimitTestHost.CreateProductionHost(platform);
        using var client = host.CreateClient();

        const string authorizePath = "/v1/connect/authorize?client_id=ariadnev-feed-web&redirect_uri=https%3A%2F%2Ffeed.ariadnev.com%2Fauth%2Fcallback&response_type=code&scope=openid%20profile%20api&code_challenge=E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM&code_challenge_method=S256";
        for (var i = 1; i <= 20; i++)
        {
            var path = i switch
            {
                <= 10 => authorizePath,
                <= 15 => "/v1/connect/github/callback",
                _ => "/v1/connect/endsession",
            };
            using var response = await SendGetAsync(client, path, "198.51.100.40", token);
            Assert.NotEqual(HttpStatusCode.TooManyRequests, response.StatusCode);
            AssertHeaderSingle(response, "RateLimit-Policy", "\"navigation\";q=20;w=60");
            AssertRateLimitHeader(response, "navigation", expectedRemaining: 20 - i);
        }

        foreach (var blockedPath in new[] { "/v1/connect/endsession", "/v1/connect/github/callback" })
        {
            using var rejected = await SendGetAsync(client, blockedPath, "198.51.100.40", token);
            await AssertProblem429Async(rejected, "navigation", limit: 20, token);
        }
    }

    [Fact]
    public async Task Ipv6AddressesShareSlash64BucketAndIsolateDifferentPrefixesAndIpv4Mapped()
    {
        var token = TestContext.Current.CancellationToken;
        var extraSettings = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["RateLimits:RestPermitLimit"] = "3",
        };
        await using var host = RateLimitTestHost.CreateProductionHost(platform, extraSettings);
        using var client = host.CreateClient();

        using (var first = await SendGetAsync(client, "/v1", "2001:db8:1:2::1", token))
        {
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            AssertRateLimitHeader(first, "rest", expectedRemaining: 2);
        }

        using (var second = await SendGetAsync(client, "/v1", "2001:db8:1:2:ffff::99", token))
        {
            Assert.Equal(HttpStatusCode.OK, second.StatusCode);
            AssertRateLimitHeader(second, "rest", expectedRemaining: 1);
        }

        using (var third = await SendGetAsync(client, "/v1", "2001:db8:1:2:1234::5678", token))
        {
            Assert.Equal(HttpStatusCode.OK, third.StatusCode);
            AssertRateLimitHeader(third, "rest", expectedRemaining: 0);
        }

        using (var fourth = await SendGetAsync(client, "/v1", "2001:db8:1:2::42", token))
        {
            await AssertProblem429Async(fourth, "rest", limit: 3, token);
        }

        using (var otherPrefix = await SendGetAsync(client, "/v1", "2001:db8:1:3::1", token))
        {
            Assert.Equal(HttpStatusCode.OK, otherPrefix.StatusCode);
            AssertRateLimitHeader(otherPrefix, "rest", expectedRemaining: 2);
        }

        for (var i = 1; i <= 3; i++)
        {
            using var mappedOne = await SendGetAsync(client, "/v1", "::ffff:198.51.100.51", token);
            Assert.Equal(HttpStatusCode.OK, mappedOne.StatusCode);
            AssertRateLimitHeader(mappedOne, "rest", expectedRemaining: 3 - i);
        }

        using (var mappedOneRejected = await SendGetAsync(client, "/v1", "::ffff:198.51.100.51", token))
        {
            await AssertProblem429Async(mappedOneRejected, "rest", limit: 3, token);
        }

        using var mappedTwo = await SendGetAsync(client, "/v1", "::ffff:198.51.100.52", token);
        Assert.Equal(HttpStatusCode.OK, mappedTwo.StatusCode);
        AssertRateLimitHeader(mappedTwo, "rest", expectedRemaining: 2);
    }

    [Fact]
    public async Task ChallengeResponsesUnderV1CarryCacheControlNoStoreWithoutVaryChanges()
    {
        var token = TestContext.Current.CancellationToken;
        await using var prodHost = RateLimitTestHost.CreateProductionHost(platform);
        using var prodClient = prodHost.CreateClient();

        using (var unauthorized = await SendGetAsync(prodClient, "/v1/me", "198.51.100.60", token))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
            Assert.NotNull(unauthorized.Headers.CacheControl);
            Assert.True(unauthorized.Headers.CacheControl.NoStore);
            Assert.False(unauthorized.Headers.CacheControl.Public);
            Assert.Empty(unauthorized.Headers.Vary);
        }

        var extraSettings = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["RateLimits:Enabled"] = "true",
            ["Hosting:TrustedProxyNetworks:0"] = "127.0.0.1/32",
        };
        await using var idHost = await RateLimitTestHost.CreateDevelopmentIdentityHostAsync(platform, extraSettings, token);
        using var idClient = idHost.CreateClient();
        using var standInHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });

        idHost.StandIn.State.CurrentUser = new GitHubStandInUser(830001, "forbidden-member", "Forbidden Member", null);
        var noApiScope = await OAuthTestHelpers.CompleteSignInFlowAsync(
            idClient,
            standInHttp,
            idHost.WebClientSecret,
            scope: "openid profile",
            cancellationToken: token);

        using var forbidden = await SendGetAsync(idClient, "/v1/me", "198.51.100.61", token, noApiScope.AccessToken);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.NotNull(forbidden.Headers.CacheControl);
        Assert.True(forbidden.Headers.CacheControl.NoStore);
        Assert.False(forbidden.Headers.CacheControl.Public);
        Assert.Empty(forbidden.Headers.Vary);
    }

    [Fact]
    public async Task DevelopmentEnvironmentAppliesNoRateLimitOrHeaders()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await RateLimitTestHost.CreateDevelopmentIdentityHostAsync(platform, null, token);
        using var client = host.CreateClient();

        for (var i = 0; i < 130; i++)
        {
            using var response = await client.GetAsync("/v1", token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.False(response.Headers.Contains("RateLimit-Policy"));
            Assert.False(response.Headers.Contains("RateLimit"));
            Assert.False(response.Headers.Contains("Retry-After"));
        }
    }

    [Fact]
    public async Task QuotaStoreEvictsExpiredBucketsAndCapsMemoryUnderActiveHighCardinalityFlood()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new MutableTimeProvider(DateTimeOffset.UtcNow);
        var extraSettings = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["RateLimits:RestPermitLimit"] = "3",
            ["RateLimits:MaxBuckets"] = "50",
            ["RateLimits:WindowSeconds"] = "60",
        };
        await using var host = RateLimitTestHost.CreateProductionHost(platform, extraSettings, clock);
        using var client = host.CreateClient();

        for (var i = 0; i < 45; i++)
        {
            using var fill = await SendGetAsync(client, "/v1", string.Create(CultureInfo.InvariantCulture, $"2001:db8:aa:{i:x}::1"), token);
            Assert.Equal(HttpStatusCode.OK, fill.StatusCode);
        }

        clock.Advance(TimeSpan.FromSeconds(35));
        for (var i = 0; i < 3; i++)
        {
            using var active = await SendGetAsync(client, "/v1", "2001:db8:bb:1::1", token);
            Assert.Equal(HttpStatusCode.OK, active.StatusCode);
        }

        clock.Advance(TimeSpan.FromSeconds(30));
        for (var i = 0; i < 10; i++)
        {
            using var sweepTrigger = await SendGetAsync(client, "/v1", string.Create(CultureInfo.InvariantCulture, $"2001:db8:cc:{i:x}::1"), token);
            Assert.Equal(HttpStatusCode.OK, sweepTrigger.StatusCode);
        }

        using (var stillBlocked = await SendGetAsync(client, "/v1", "2001:db8:bb:1::1", token))
        {
            await AssertProblem429Async(stillBlocked, "rest", limit: 3, token);
        }

        clock.Advance(TimeSpan.FromSeconds(135));
        using (var oldestActive = await SendGetAsync(client, "/v1", "2001:db8:dd:1::1", token))
        {
            Assert.Equal(HttpStatusCode.OK, oldestActive.StatusCode);
            AssertRateLimitHeader(oldestActive, "rest", expectedRemaining: 2);
        }

        clock.Advance(TimeSpan.FromSeconds(1));
        for (var i = 0; i < 60; i++)
        {
            using var flood = await SendGetAsync(client, "/v1", string.Create(CultureInfo.InvariantCulture, $"2001:db8:ee:{i:x}::1"), token);
            Assert.Equal(HttpStatusCode.OK, flood.StatusCode);
        }

        using var afterCapTrim = await SendGetAsync(client, "/v1", "2001:db8:dd:1::1", token);
        Assert.Equal(HttpStatusCode.OK, afterCapTrim.StatusCode);
        AssertRateLimitHeader(afterCapTrim, "rest", expectedRemaining: 2);
    }

    private static async Task<string> ObtainCodeAsync(
        HttpClient apiClient,
        HttpClient standInHttp,
        string codeChallenge,
        string forwardedFor,
        CancellationToken cancellationToken)
    {
        var authorizeUrl = OAuthTestHelpers.BuildAuthorizeUrl(codeChallenge, "rl-" + Guid.NewGuid().ToString("N"));
        using var authorizeRequest = new HttpRequestMessage(HttpMethod.Get, authorizeUrl);
        authorizeRequest.Headers.TryAddWithoutValidation("X-Forwarded-For", forwardedFor);
        using var authResponse = await apiClient.SendAsync(authorizeRequest, cancellationToken).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.Found, authResponse.StatusCode);
        var githubLocation = authResponse.Headers.Location!;
        var cookies = OAuthTestHelpers.ExtractCookieValues(authResponse);

        using var githubResponse = await standInHttp.GetAsync(githubLocation, cancellationToken).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.Found, githubResponse.StatusCode);

        var callbackRelative = githubResponse.Headers.Location!.PathAndQuery;
        using var callbackRequest = new HttpRequestMessage(HttpMethod.Get, callbackRelative);
        callbackRequest.Headers.TryAddWithoutValidation("X-Forwarded-For", forwardedFor);
        OAuthTestHelpers.ApplyCookies(callbackRequest, cookies);
        using var callbackResponse = await apiClient.SendAsync(callbackRequest, cancellationToken).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.Found, callbackResponse.StatusCode);

        var updatedCookies = OAuthTestHelpers.ExtractCookieValues(callbackResponse);
        foreach (var pair in updatedCookies)
        {
            cookies[pair.Key] = pair.Value;
        }

        var resumeUri = callbackResponse.Headers.Location!.IsAbsoluteUri
            ? callbackResponse.Headers.Location!.PathAndQuery
            : callbackResponse.Headers.Location!.OriginalString;
        using var secondAuthRequest = new HttpRequestMessage(HttpMethod.Get, resumeUri);
        secondAuthRequest.Headers.TryAddWithoutValidation("X-Forwarded-For", forwardedFor);
        OAuthTestHelpers.ApplyCookies(secondAuthRequest, cookies);
        using var secondAuthResponse = await apiClient.SendAsync(secondAuthRequest, cancellationToken).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.Found, secondAuthResponse.StatusCode);

        var redirect = secondAuthResponse.Headers.Location!;
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(redirect.Query);
        return query["code"].ToString();
    }

    private static Task<HttpResponseMessage> SendGetAsync(
        HttpClient client,
        string path,
        string forwardedFor,
        CancellationToken cancellationToken,
        string? bearerToken = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.TryAddWithoutValidation("X-Forwarded-For", forwardedFor);
        if (!string.IsNullOrWhiteSpace(bearerToken))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        }

        return client.SendAsync(request, cancellationToken);
    }

    private static Task<HttpResponseMessage> SendFormPostAsync(
        HttpClient client,
        string path,
        string forwardedFor,
        string? basicClientSecret,
        Dictionary<string, string?> formValues,
        CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new FormUrlEncodedContent(formValues!),
        };
        request.Headers.TryAddWithoutValidation("X-Forwarded-For", forwardedFor);
        if (!string.IsNullOrWhiteSpace(basicClientSecret))
        {
            request.Headers.Authorization = OAuthTestHelpers.BasicAuth(IdentityTestHost.WebClientId, basicClientSecret);
        }

        return client.SendAsync(request, cancellationToken);
    }

    private static async Task AssertProblem429Async(
        HttpResponseMessage response,
        string expectedPolicy,
        int limit,
        CancellationToken cancellationToken)
    {
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal(Problems.MediaType, response.Content.Headers.ContentType?.MediaType);
        AssertRetryAfterAndHeaders(response, expectedPolicy, limit);

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        using var document = JsonDocument.Parse(body);
        Assert.Equal(429, document.RootElement.GetProperty("status").GetInt32());
        Assert.Equal("Too many requests", document.RootElement.GetProperty("title").GetString());
    }

    private static async Task AssertOAuth429Async(
        HttpResponseMessage response,
        string expectedPolicy,
        int limit,
        CancellationToken cancellationToken)
    {
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.NotNull(response.Headers.CacheControl);
        Assert.True(response.Headers.CacheControl.NoStore);
        AssertRetryAfterAndHeaders(response, expectedPolicy, limit);

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        using var document = JsonDocument.Parse(body);
        Assert.Equal("temporarily_unavailable", document.RootElement.GetProperty("error").GetString());
        Assert.False(string.IsNullOrWhiteSpace(document.RootElement.GetProperty("error_description").GetString()));
    }

    private static void AssertRetryAfterAndHeaders(HttpResponseMessage response, string expectedPolicy, int limit)
    {
        AssertHeaderSingle(
            response,
            "RateLimit-Policy",
            string.Create(CultureInfo.InvariantCulture, $"\"{expectedPolicy}\";q={limit};w=60"));
        AssertRateLimitHeader(response, expectedPolicy, expectedRemaining: 0);

        Assert.True(response.Headers.TryGetValues("Retry-After", out var retryValues));
        var retryText = Assert.Single(retryValues);
        Assert.True(int.TryParse(retryText, NumberStyles.None, CultureInfo.InvariantCulture, out var retrySeconds));
        Assert.InRange(retrySeconds, 1, 60);
    }

    private static void AssertHeaderSingle(HttpResponseMessage response, string name, string expected)
    {
        Assert.True(response.Headers.TryGetValues(name, out var values), $"Expected header '{name}' to be present.");
        Assert.Equal(expected, Assert.Single(values));
    }

    private static void AssertRateLimitHeader(HttpResponseMessage response, string expectedPolicy, int expectedRemaining)
    {
        Assert.True(response.Headers.TryGetValues("RateLimit", out var values), "Expected header 'RateLimit' to be present.");
        var value = Assert.Single(values);
        var expectedPrefix = string.Create(CultureInfo.InvariantCulture, $"\"{expectedPolicy}\";r={expectedRemaining};t=");
        Assert.StartsWith(expectedPrefix, value, StringComparison.Ordinal);
        var resetText = value[expectedPrefix.Length..];
        Assert.True(int.TryParse(resetText, NumberStyles.None, CultureInfo.InvariantCulture, out var resetSeconds));
        Assert.InRange(resetSeconds, 1, 60);
    }

    private sealed class RateLimitTestHost : IAsyncDisposable
    {
        private readonly WebApplicationFactory<ApiHost> _factory;
        private readonly string? _certDir;
        private readonly GitHubStandInServer? _standIn;

        private RateLimitTestHost(
            WebApplicationFactory<ApiHost> factory,
            string? certDir,
            GitHubStandInServer? standIn,
            string webClientSecret)
        {
            _factory = factory;
            _certDir = certDir;
            _standIn = standIn;
            WebClientSecret = webClientSecret;
        }

        public GitHubStandInServer StandIn => _standIn ?? throw new InvalidOperationException("No GitHub stand-in configured.");

        public string WebClientSecret { get; }

        public HttpClient CreateClient() =>
            _factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                BaseAddress = _standIn is null
                    ? new Uri($"https://{PublicHost}/")
                    : new Uri("http://localhost:18081/"),
                AllowAutoRedirect = false,
                HandleCookies = false,
            });

        public static RateLimitTestHost CreateProductionHost(
            PlatformContainers platform,
            IReadOnlyDictionary<string, string?>? extraSettings = null,
            TimeProvider? timeProvider = null)
        {
            var (dir, password, signing, encryption, dp) = CreateTempCerts();
            var settings = new Dictionary<string, string?>(platform.ConnectionSettings, StringComparer.Ordinal)
            {
                ["AllowedHosts"] = $"{PublicHost};localhost",
                ["Hosting:TrustedProxyNetworks:0"] = "127.0.0.1/32",
                ["Identity:Issuer"] = $"https://{PublicHost}/v1/",
                ["Identity:SigningCertificates:0:Path"] = signing,
                ["Identity:SigningCertificates:0:Password"] = password,
                ["Identity:EncryptionCertificates:0:Path"] = encryption,
                ["Identity:EncryptionCertificates:0:Password"] = password,
                ["Identity:DataProtectionCertificates:0:Path"] = dp,
                ["Identity:DataProtectionCertificates:0:Password"] = password,
                ["Identity:Clients:Web:ClientSecret"] = "test-prod-rate-limit-secret",
            };
            if (extraSettings is not null)
            {
                foreach (var entry in extraSettings)
                {
                    settings[entry.Key] = entry.Value;
                }
            }

            var factory = new WebApplicationFactory<ApiHost>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Production");
                foreach (var entry in settings)
                {
                    builder.UseSetting(entry.Key, entry.Value);
                }

                builder.ConfigureServices(services =>
                {
                    services.AddSingleton<IStartupFilter>(new LoopbackProxyStartupFilter());
                    if (timeProvider is not null)
                    {
                        services.AddSingleton(timeProvider);
                    }
                });
            });

            return new RateLimitTestHost(factory, dir, null, "test-prod-rate-limit-secret");
        }

        public static async Task<RateLimitTestHost> CreateDevelopmentIdentityHostAsync(
            PlatformContainers platform,
            IReadOnlyDictionary<string, string?>? extraSettings,
            CancellationToken cancellationToken)
        {
            var webSecret = "test-web-" + Guid.NewGuid().ToString("N");
            var ghId = "test-gh-id-" + Guid.NewGuid().ToString("N");
            var ghSecret = "test-gh-sec-" + Guid.NewGuid().ToString("N");
            var standIn = await GitHubStandInServer.StartAsync(ghId, ghSecret, cancellationToken).ConfigureAwait(false);

            var settings = new Dictionary<string, string?>(platform.ConnectionSettings, StringComparer.Ordinal)
            {
                ["AllowedHosts"] = $"{PublicHost};localhost",
                ["Identity:Issuer"] = IdentityTestHost.Issuer,
                ["Identity:UseEphemeralKeys"] = "true",
                ["Identity:Clients:Web:ClientId"] = IdentityTestHost.WebClientId,
                ["Identity:Clients:Web:ClientSecret"] = webSecret,
                ["Identity:Clients:Web:RedirectUris:0"] = IdentityTestHost.RedirectUri,
                ["Identity:Clients:Web:PostLogoutRedirectUris:0"] = IdentityTestHost.PostLogoutRedirectUri,
                ["Identity:GitHub:ClientId"] = ghId,
                ["Identity:GitHub:ClientSecret"] = ghSecret,
                ["Identity:GitHub:AuthorizationEndpoint"] = standIn.AuthorizationEndpoint.AbsoluteUri,
                ["Identity:GitHub:TokenEndpoint"] = standIn.TokenEndpoint.AbsoluteUri,
                ["Identity:GitHub:UserInformationEndpoint"] = standIn.UserInformationEndpoint.AbsoluteUri,
            };
            if (extraSettings is not null)
            {
                foreach (var entry in extraSettings)
                {
                    settings[entry.Key] = entry.Value;
                }
            }

            var factory = new WebApplicationFactory<ApiHost>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Development");
                foreach (var entry in settings)
                {
                    builder.UseSetting(entry.Key, entry.Value);
                }

                builder.ConfigureServices(static services =>
                    services.AddSingleton<IStartupFilter>(new LoopbackProxyStartupFilter()));
            });

            return new RateLimitTestHost(factory, null, standIn, webSecret);
        }

        private static (string Dir, string Password, string Signing, string Encryption, string Dp) CreateTempCerts()
        {
            var dir = Path.Combine(Path.GetTempPath(), "ariadnev-rl-certs-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var password = Guid.NewGuid().ToString("N");
            var signing = Path.Combine(dir, "signing.pfx");
            var encryption = Path.Combine(dir, "encryption.pfx");
            var dp = Path.Combine(dir, "dp.pfx");
            WriteCert(signing, "CN=RateLimit Signing", X509KeyUsageFlags.DigitalSignature, password);
            WriteCert(encryption, "CN=RateLimit Encryption", X509KeyUsageFlags.KeyEncipherment, password);
            WriteCert(dp, "CN=RateLimit DP", X509KeyUsageFlags.KeyEncipherment, password);
            return (dir, password, signing, encryption, dp);
        }

        private static void WriteCert(string path, string subject, X509KeyUsageFlags usage, string password)
        {
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509KeyUsageExtension(usage, critical: true));
            var now = DateTimeOffset.UtcNow;
            using var cert = request.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(7));
            File.WriteAllBytes(path, cert.Export(X509ContentType.Pfx, password));
        }

        public async ValueTask DisposeAsync()
        {
            await _factory.DisposeAsync().ConfigureAwait(false);
            if (_standIn is not null)
            {
                await _standIn.DisposeAsync().ConfigureAwait(false);
            }

            if (_certDir is not null && Directory.Exists(_certDir))
            {
                Directory.Delete(_certDir, recursive: true);
            }
        }
    }

    private sealed class LoopbackProxyStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) =>
            app =>
            {
                app.Use(static (context, innerNext) =>
                {
                    context.Connection.RemoteIpAddress ??= IPAddress.Loopback;
                    return innerNext(context);
                });
                next(app);
            };
    }

    private sealed class MutableTimeProvider(DateTimeOffset initialUtcNow) : TimeProvider
    {
        private long _utcTicks = initialUtcNow.UtcTicks;

        public override DateTimeOffset GetUtcNow() =>
            new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);

        public void Advance(TimeSpan delta) =>
            Interlocked.Add(ref _utcTicks, delta.Ticks);
    }
}
