using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using AriadnevFeed.Api.Identity;
using AriadnevFeed.Tests.GitHubStandIn;
using AriadnevFeed.Tests.Support;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Server;
using Xunit;

namespace AriadnevFeed.Api.IntegrationTests.Identity;

public sealed class OAuthSecurityTests(PlatformContainers platform) : IClassFixture<PlatformContainers>
{
    [Fact]
    public async Task RejectsInvalidAuthorizeParametersAndBadTokenExchanges()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await IdentityTestHost.CreateAsync(platform, cancellationToken: token);
        using var apiClient = host.CreateApiClient();
        using var standInHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });

        // Missing PKCE -> redirect with OAuth error (no code)
        var missingPkce = OAuthTestHelpers.BuildAuthorizeUrl(string.Empty, "s1", codeChallengeMethod: null);
        await AssertAuthorizeErrorAsync(apiClient, missingPkce, "invalid_request", token);

        // Plain PKCE method -> rejected
        var plainPkce = OAuthTestHelpers.BuildAuthorizeUrl("plain-verifier-value-that-is-long-enough-for-pkce-check", "s2", codeChallengeMethod: "plain");
        await AssertAuthorizeErrorAsync(apiClient, plainPkce, "invalid_request", token);

        // Unknown scope -> rejected
        var (_, challenge) = OAuthTestHelpers.CreatePkceS256();
        var unknownScope = OAuthTestHelpers.BuildAuthorizeUrl(challenge, "s3", scope: "openid unknown_scope");
        await AssertAuthorizeErrorAsync(apiClient, unknownScope, "invalid_scope", token);

        // Unregistered redirect URI -> 400 (must NOT redirect to unregistered URI)
        var badRedirect = OAuthTestHelpers.BuildAuthorizeUrl(challenge, "s4", redirectUri: "https://evil.example/cb");
        using var badRedirectResponse = await apiClient.GetAsync(badRedirect, token);
        Assert.Equal(HttpStatusCode.BadRequest, badRedirectResponse.StatusCode);
        Assert.Null(badRedirectResponse.Headers.Location);

        // Wrong PKCE verifier & wrong client secret on token endpoint
        var (verifier, validChallenge) = OAuthTestHelpers.CreatePkceS256();
        var code = await ObtainAuthorizationCodeAsync(apiClient, standInHttp, validChallenge, token);

        using var wrongSecret = await ExchangeCodeAsync(apiClient, code, verifier, "wrong-client-secret", token);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongSecret.StatusCode);
        AssertNoTokensInBody(await wrongSecret.Content.ReadAsStringAsync(token));

        using var wrongVerifier = await ExchangeCodeAsync(apiClient, code, "wrong-verifier-value-for-pkce-check-1234567890", host.WebClientSecret, token);
        Assert.Equal(HttpStatusCode.BadRequest, wrongVerifier.StatusCode);
        AssertNoTokensInBody(await wrongVerifier.Content.ReadAsStringAsync(token));
    }

    [Fact]
    public async Task RejectsExpiredAuthorizationCode()
    {
        var token = TestContext.Current.CancellationToken;
        var extraSettings = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Identity:AuthorizationCodeLifetime"] = "00:00:01",
        };
        await using var host = await IdentityTestHost.CreateAsync(platform, extraSettings, cancellationToken: token);
        using var apiClient = host.CreateApiClient();
        using var standInHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });

        var (verifier, challenge) = OAuthTestHelpers.CreatePkceS256();
        var code = await ObtainAuthorizationCodeAsync(apiClient, standInHttp, challenge, token);
        await Task.Delay(TimeSpan.FromSeconds(1.5), token);

        using var response = await ExchangeCodeAsync(apiClient, code, verifier, host.WebClientSecret, token);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        AssertNoTokensInBody(await response.Content.ReadAsStringAsync(token));
    }

    [Fact]
    public async Task EndSessionRequiresValidHintAcceptsExpiredHintAndGuardsCookie()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await IdentityTestHost.CreateAsync(platform, cancellationToken: token);
        using var apiClient = host.CreateApiClient();
        using var standInHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });

        host.StandIn.State.CurrentUser = new GitHubStandInUser(441101, "end-session-user-a", "End Session User A", null);
        var signIn = await OAuthTestHelpers.CompleteSignInFlowAsync(apiClient, standInHttp, host.WebClientSecret, cancellationToken: token);

        host.StandIn.State.CurrentUser = new GitHubStandInUser(441102, "end-session-user-b", "End Session User B", null);
        var otherSignIn = await OAuthTestHelpers.CompleteSignInFlowAsync(apiClient, standInHttp, host.WebClientSecret, prompt: "login", cancellationToken: token);

        // No hint -> 400 Problem, cookie untouched
        await AssertEndSessionRejectedWithoutClearingCookieAsync(
            apiClient,
            signIn.Cookies,
            QueryHelpers.AddQueryString("/v1/connect/endsession", "post_logout_redirect_uri", IdentityTestHost.PostLogoutRedirectUri),
            token);

        // Forged hint -> 400 Problem, cookie untouched
        await AssertEndSessionRejectedWithoutClearingCookieAsync(
            apiClient,
            signIn.Cookies,
            BuildEndSessionUrl(CreateForgedIdToken(), IdentityTestHost.PostLogoutRedirectUri),
            token);

        // Unregistered post_logout_redirect_uri -> 400 Problem, cookie untouched
        await AssertEndSessionRejectedWithoutClearingCookieAsync(
            apiClient,
            signIn.Cookies,
            BuildEndSessionUrl(signIn.IdToken!, "https://evil.example/"),
            token);

        // Another user's valid ID token -> redirects without clearing the victim's sign-in cookie
        await AssertEndSessionPreservesCookieAndRedirectsAsync(apiClient, signIn.Cookies, otherSignIn.IdToken!, token);

        // Valid ID token with no cookie present -> redirects cleanly without emitting a sign-out cookie
        await AssertEndSessionPreservesCookieAndRedirectsAsync(apiClient, new Dictionary<string, string>(StringComparer.Ordinal), signIn.IdToken!, token);

        // Valid fresh ID token for the cookie's subject -> signs out cookie and redirects
        await AssertEndSessionClearsCookieAndRedirectsAsync(apiClient, signIn.Cookies, signIn.IdToken!, token);

        // Expired ID token (10 minutes past exp, beyond 5-min clock skew) for the cookie's subject -> still accepted and clears cookie
        var expiredIdToken = CreateExpiredSignedIdToken(host, signIn.IdToken!);
        await AssertEndSessionClearsCookieAndRedirectsAsync(apiClient, signIn.Cookies, expiredIdToken, token);
    }

    private static string BuildEndSessionUrl(string idTokenHint, string postLogoutRedirectUri) =>
        QueryHelpers.AddQueryString("/v1/connect/endsession", new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["id_token_hint"] = idTokenHint,
            ["post_logout_redirect_uri"] = postLogoutRedirectUri,
        });

    private static async Task AssertEndSessionPreservesCookieAndRedirectsAsync(
        HttpClient apiClient,
        IDictionary<string, string> cookies,
        string idTokenHint,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            BuildEndSessionUrl(idTokenHint, IdentityTestHost.PostLogoutRedirectUri));
        OAuthTestHelpers.ApplyCookies(request, cookies);
        using var response = await apiClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(IdentityTestHost.PostLogoutRedirectUri, response.Headers.Location?.AbsoluteUri);
        AssertCookieNotCleared(response);
    }

    private static async Task AssertEndSessionClearsCookieAndRedirectsAsync(
        HttpClient apiClient,
        IDictionary<string, string> cookies,
        string idTokenHint,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            BuildEndSessionUrl(idTokenHint, IdentityTestHost.PostLogoutRedirectUri));
        OAuthTestHelpers.ApplyCookies(request, cookies);
        using var response = await apiClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(IdentityTestHost.PostLogoutRedirectUri, response.Headers.Location?.AbsoluteUri);
        AssertCookieCleared(response);
    }

    [Theory]
    [InlineData("https://evil.example/steal")]
    [InlineData("//evil.example/steal")]
    [InlineData(@"/\evil.example/steal")]
    [InlineData("/v1/other?client_id=ariadnev-feed-web")]
    public async Task RejectsUnsafeReturnUrlsWithBadRequestAndNoLocationHeader(string unsafeReturnUrl)
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await IdentityTestHost.CreateAsync(
            platform,
            configureTestMiddleware: OAuthTestHelpers.MapTestReturnUrlChallengeEndpoint,
            cancellationToken: token);
        using var apiClient = host.CreateApiClient();
        using var standInHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });

        var cookies = new Dictionary<string, string>(StringComparer.Ordinal);
        var triggerUrl = QueryHelpers.AddQueryString("/test-support/challenge-return-url", "returnUrl", unsafeReturnUrl);
        using var challengeResponse = await apiClient.GetAsync(triggerUrl, token);
        Assert.Equal(HttpStatusCode.Redirect, challengeResponse.StatusCode);
        OAuthTestHelpers.MergeCookies(cookies, challengeResponse);
        var standInUri = challengeResponse.Headers.Location!;

        using var standInResponse = await standInHttp.GetAsync(standInUri, token);
        Assert.Equal(HttpStatusCode.Redirect, standInResponse.StatusCode);
        var callbackUri = standInResponse.Headers.Location!;

        using var callbackRequest = new HttpRequestMessage(HttpMethod.Get, callbackUri.PathAndQuery);
        OAuthTestHelpers.ApplyCookies(callbackRequest, cookies);
        using var callbackResponse = await apiClient.SendAsync(callbackRequest, token);
        Assert.Equal(HttpStatusCode.BadRequest, callbackResponse.StatusCode);
        Assert.Null(callbackResponse.Headers.Location);
        Assert.Equal("application/problem+json", callbackResponse.Content.Headers.ContentType?.MediaType);
    }

    [Theory]
    [InlineData("Identity:GitHub:AuthorizationEndpoint", "http://127.0.0.1:19000/login/oauth/authorize")]
    [InlineData("Identity:GitHub:TokenEndpoint", "http://127.0.0.1:19000/login/oauth/access_token")]
    [InlineData("Identity:GitHub:UserInformationEndpoint", "http://127.0.0.1:19000/user")]
    public void ProductionRefusesStartupWhenGitHubEndpointOverrideIsConfigured(string settingKey, string settingValue)
    {
        var settings = new Dictionary<string, string?>(platform.ConnectionSettings, StringComparer.Ordinal)
        {
            ["Identity:Issuer"] = "https://api.ariadnev.com/v1/",
            ["Identity:Clients:Web:ClientSecret"] = "prod-test-" + Guid.NewGuid().ToString("N"),
            [settingKey] = settingValue,
        };

        using var factory = new WebApplicationFactory<ApiHost>().WithWebHostBuilder(host =>
        {
            host.UseEnvironment(Environments.Production);
            host.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
        });

        var exception = Assert.Throws<InvalidOperationException>(() => _ = factory.CreateClient());
        Assert.Contains(settingKey, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionRefusesStartupWhenUseEphemeralKeysIsEnabled()
    {
        var settings = new Dictionary<string, string?>(platform.ConnectionSettings, StringComparer.Ordinal)
        {
            ["Identity:Issuer"] = "https://api.ariadnev.com/v1/",
            ["Identity:UseEphemeralKeys"] = "true",
            ["Identity:Clients:Web:ClientSecret"] = "prod-test-" + Guid.NewGuid().ToString("N"),
        };

        using var factory = new WebApplicationFactory<ApiHost>().WithWebHostBuilder(host =>
        {
            host.UseEnvironment(Environments.Production);
            host.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
        });

        var exception = Assert.Throws<InvalidOperationException>(() => _ = factory.CreateClient());
        Assert.Contains("Identity:UseEphemeralKeys", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("/v1/")]
    [InlineData("http://feed.ariadnev.com/v1/")]
    [InlineData("https://feed.ariadnev.com/")]
    [InlineData("https://feed.ariadnev.com/v1")]
    [InlineData("https://feed.ariadnev.com/v1/?extra=1")]
    [InlineData("https://feed.ariadnev.com/not-v1/")]
    public void ProductionRefusesStartupWhenIssuerIsMissingOrInvalid(string issuer)
    {
        var settings = new Dictionary<string, string?>(platform.ConnectionSettings, StringComparer.Ordinal)
        {
            ["Identity:Issuer"] = issuer,
            ["Identity:Clients:Web:ClientSecret"] = "prod-test-" + Guid.NewGuid().ToString("N"),
        };

        using var factory = new WebApplicationFactory<ApiHost>().WithWebHostBuilder(host =>
        {
            host.UseEnvironment(Environments.Production);
            host.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
        });

        var exception = Assert.Throws<InvalidOperationException>(() => _ = factory.CreateClient());
        Assert.Contains("Identity:Issuer", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProductionAcceptsValidHttpsIssuerWithV1SuffixWhenCertificatesAreConfigured()
    {
        var token = TestContext.Current.CancellationToken;
        var certDir = Path.Combine(Path.GetTempPath(), $"ariadnev-prod-certs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(certDir);
        try
        {
            var password = Guid.NewGuid().ToString("N");
            var signingPath = WriteTestPkcs12Certificate(certDir, "signing.pfx", "CN=Test Signing", X509KeyUsageFlags.DigitalSignature, password);
            var encryptionPath = WriteTestPkcs12Certificate(certDir, "encryption.pfx", "CN=Test Encryption", X509KeyUsageFlags.KeyEncipherment, password);
            var dataProtectionPath = WriteTestPkcs12Certificate(certDir, "dp.pfx", "CN=Test Data Protection", X509KeyUsageFlags.KeyEncipherment, password);

            var settings = new Dictionary<string, string?>(platform.ConnectionSettings, StringComparer.Ordinal)
            {
                ["Identity:Issuer"] = "https://feed.ariadnev.com/v1/",
                ["Identity:SigningCertificate:Path"] = signingPath,
                ["Identity:SigningCertificate:Password"] = password,
                ["Identity:EncryptionCertificate:Path"] = encryptionPath,
                ["Identity:EncryptionCertificate:Password"] = password,
                ["Identity:DataProtectionCertificates:0:Path"] = dataProtectionPath,
                ["Identity:DataProtectionCertificates:0:Password"] = password,
                ["Identity:Clients:Web:ClientSecret"] = "prod-test-" + Guid.NewGuid().ToString("N"),
            };

            await using var factory = new WebApplicationFactory<ApiHost>().WithWebHostBuilder(host =>
            {
                host.UseEnvironment(Environments.Production);
                foreach (var pair in settings)
                {
                    host.UseSetting(pair.Key, pair.Value);
                }
            });

            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                BaseAddress = new Uri("https://feed.ariadnev.com/"),
            });
            using var discovery = await client.GetAsync("/v1/.well-known/openid-configuration", token);
            Assert.Equal(HttpStatusCode.OK, discovery.StatusCode);

            using var doc = JsonDocument.Parse(await discovery.Content.ReadAsStringAsync(token));
            Assert.Equal("https://feed.ariadnev.com/v1/", doc.RootElement.GetProperty("issuer").GetString());
        }
        finally
        {
            Directory.Delete(certDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("Identity:AuthorizationCodeLifetime", "00:00:05")]
    [InlineData("Identity:RefreshTokenReuseLeeway", "00:00:01")]
    public void ProductionRefusesStartupWhenTestLifetimeOverrideIsConfigured(string settingKey, string settingValue)
    {
        var settings = new Dictionary<string, string?>(platform.ConnectionSettings, StringComparer.Ordinal)
        {
            ["Identity:Issuer"] = "https://feed.ariadnev.com/v1/",
            ["Identity:Clients:Web:ClientSecret"] = "prod-test-" + Guid.NewGuid().ToString("N"),
            [settingKey] = settingValue,
        };

        using var factory = new WebApplicationFactory<ApiHost>().WithWebHostBuilder(host =>
        {
            host.UseEnvironment(Environments.Production);
            host.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
        });

        var exception = Assert.Throws<InvalidOperationException>(() => _ = factory.CreateClient());
        Assert.Contains(settingKey, exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Identity:Clients:Web:RedirectUris:0", "/relative/callback", "Identity:Clients:Web:RedirectUris")]
    [InlineData("Identity:Clients:Web:RedirectUris:0", "://invalid-uri", "Identity:Clients:Web:RedirectUris")]
    [InlineData("Identity:Clients:Web:PostLogoutRedirectUris:0", "/relative/logout", "Identity:Clients:Web:PostLogoutRedirectUris")]
    [InlineData("Identity:Clients:Web:PostLogoutRedirectUris:0", "not a valid uri", "Identity:Clients:Web:PostLogoutRedirectUris")]
    public void StartupFailsWhenConfiguredWebClientRedirectUriIsInvalid(
        string settingKey,
        string settingValue,
        string expectedSettingName)
    {
        var settings = new Dictionary<string, string?>(platform.ConnectionSettings, StringComparer.Ordinal)
        {
            ["Identity:Issuer"] = IdentityTestHost.Issuer,
            ["Identity:UseEphemeralKeys"] = "true",
            ["Identity:Clients:Web:ClientSecret"] = "dev-test-" + Guid.NewGuid().ToString("N"),
            [settingKey] = settingValue,
        };

        using var factory = new WebApplicationFactory<ApiHost>().WithWebHostBuilder(host =>
        {
            host.UseEnvironment(Environments.Development);
            host.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
        });

        var exception = Assert.Throws<InvalidOperationException>(() => _ = factory.CreateClient());
        Assert.Contains(expectedSettingName, exception.Message, StringComparison.Ordinal);
    }

    private static async Task AssertAuthorizeErrorAsync(
        HttpClient apiClient,
        string authorizeUrl,
        string expectedError,
        CancellationToken cancellationToken)
    {
        using var response = await apiClient.GetAsync(authorizeUrl, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Redirect)
        {
            var location = response.Headers.Location;
            Assert.NotNull(location);
            var query = QueryHelpers.ParseQuery(location.Query);
            Assert.Equal(expectedError, query["error"].ToString());
            Assert.False(query.ContainsKey("code"));
        }
        else
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            Assert.Contains(expectedError, body, StringComparison.Ordinal);
        }
    }

    private static async Task<string> ObtainAuthorizationCodeAsync(
        HttpClient apiClient,
        HttpClient standInHttp,
        string codeChallenge,
        CancellationToken cancellationToken)
    {
        var authorizeUrl = OAuthTestHelpers.BuildAuthorizeUrl(codeChallenge, Guid.NewGuid().ToString("N"));
        var cookies = new Dictionary<string, string>(StringComparer.Ordinal);

        using var authResp = await apiClient.GetAsync(authorizeUrl, cancellationToken).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.Redirect, authResp.StatusCode);
        OAuthTestHelpers.MergeCookies(cookies, authResp);

        using var standInResp = await standInHttp.GetAsync(authResp.Headers.Location!, cancellationToken).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.Redirect, standInResp.StatusCode);

        using var cbReq = new HttpRequestMessage(HttpMethod.Get, standInResp.Headers.Location!.PathAndQuery);
        OAuthTestHelpers.ApplyCookies(cbReq, cookies);
        using var cbResp = await apiClient.SendAsync(cbReq, cancellationToken).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.Redirect, cbResp.StatusCode);
        OAuthTestHelpers.MergeCookies(cookies, cbResp);

        using var resumeReq = new HttpRequestMessage(HttpMethod.Get, cbResp.Headers.Location!.OriginalString);
        OAuthTestHelpers.ApplyCookies(resumeReq, cookies);
        using var resumeResp = await apiClient.SendAsync(resumeReq, cancellationToken).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.Redirect, resumeResp.StatusCode);

        var code = QueryHelpers.ParseQuery(resumeResp.Headers.Location!.Query)["code"].ToString();
        Assert.False(string.IsNullOrWhiteSpace(code));
        return code;
    }

    private static Task<HttpResponseMessage> ExchangeCodeAsync(
        HttpClient apiClient,
        string code,
        string verifier,
        string clientSecret,
        CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/connect/token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = IdentityTestHost.RedirectUri,
                ["code_verifier"] = verifier,
            }),
        };
        request.Headers.Authorization = OAuthTestHelpers.BasicAuth(IdentityTestHost.WebClientId, clientSecret);
        return apiClient.SendAsync(request, cancellationToken);
    }

    private static async Task AssertEndSessionRejectedWithoutClearingCookieAsync(
        HttpClient apiClient,
        IDictionary<string, string> cookies,
        string endSessionUrl,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, endSessionUrl);
        OAuthTestHelpers.ApplyCookies(request, cookies);
        using var response = await apiClient.SendAsync(request, cancellationToken).ConfigureAwait(false);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Null(response.Headers.Location);
        AssertCookieNotCleared(response);
    }

    private static void AssertCookieNotCleared(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues("Set-Cookie", out var setCookies))
        {
            Assert.DoesNotContain(
                setCookies,
                header => header.StartsWith(IdentityOptions.SignInCookieName + "=", StringComparison.Ordinal));
        }
    }

    private static string WriteTestPkcs12Certificate(
        string directory,
        string fileName,
        string subjectName,
        X509KeyUsageFlags usage,
        string password)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(subjectName, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(usage, critical: true));
        var now = DateTimeOffset.UtcNow;
        using var cert = request.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(1));
        var path = Path.Combine(directory, fileName);
        File.WriteAllBytes(path, cert.Export(X509ContentType.Pkcs12, password));
        return path;
    }

    private static void AssertCookieCleared(HttpResponseMessage response)
    {
        Assert.True(response.Headers.TryGetValues("Set-Cookie", out var setCookies));
        var cleared = setCookies.FirstOrDefault(header =>
            header.StartsWith(IdentityOptions.SignInCookieName + "=;", StringComparison.Ordinal));
        Assert.NotNull(cleared);
    }

    private static void AssertNoTokensInBody(string body)
    {
        Assert.DoesNotContain("access_token", body, StringComparison.Ordinal);
        Assert.DoesNotContain("id_token", body, StringComparison.Ordinal);
        Assert.DoesNotContain("refresh_token", body, StringComparison.Ordinal);
    }

    private static string CreateForgedIdToken()
    {
        var header = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes("""{"alg":"RS256"}"""));
        var payload = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes("""{"sub":"forged"}"""));
        return $"{header}.{payload}.forged-signature";
    }

    private static string CreateExpiredSignedIdToken(IdentityTestHost host, string originalIdToken)
    {
        var handler = new JsonWebTokenHandler();
        var original = handler.ReadJsonWebToken(originalIdToken);
        var serverOptions = host.Factory.Services.GetRequiredService<IOptionsMonitor<OpenIddictServerOptions>>().CurrentValue;
        var signingCredentials = serverOptions.SigningCredentials[0];

        var now = DateTime.UtcNow;
        var preservedClaims = original.Claims
            .Where(static c => c.Type is not ("nbf" or "iat" or "exp" or "iss" or "aud"))
            .Select(static c => new Claim(c.Type, c.Value, c.ValueType))
            .ToList();

        var descriptor = new SecurityTokenDescriptor
        {
            TokenType = original.Typ,
            Issuer = IdentityTestHost.Issuer,
            Audience = IdentityTestHost.WebClientId,
            Subject = new ClaimsIdentity(preservedClaims),
            NotBefore = now.AddMinutes(-25),
            IssuedAt = now.AddMinutes(-25),
            Expires = now.AddMinutes(-10),
            SigningCredentials = signingCredentials,
        };
        return handler.CreateToken(descriptor);
    }
}
