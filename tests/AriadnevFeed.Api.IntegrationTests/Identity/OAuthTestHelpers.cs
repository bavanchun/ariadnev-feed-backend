using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AriadnevFeed.Api.Identity;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.WebUtilities;
using OpenIddict.Client.AspNetCore;
using Xunit;

namespace AriadnevFeed.Api.IntegrationTests.Identity;

internal static class OAuthTestHelpers
{
    internal sealed record CompletedSignIn(
        string AuthorizationCode,
        string AccessToken,
        string? IdToken,
        string? RefreshToken,
        string SignInSetCookieHeader,
        Dictionary<string, string> Cookies);

    public static (string Verifier, string Challenge) CreatePkceS256()
    {
        var verifier = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
        var challenge = WebEncoders.Base64UrlEncode(hash);
        return (verifier, challenge);
    }

    public static string BuildAuthorizeUrl(
        string codeChallenge,
        string state,
        string scope = "openid profile offline_access api",
        string? redirectUri = IdentityTestHost.RedirectUri,
        string? codeChallengeMethod = "S256",
        string? prompt = null)
    {
        var parameters = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["client_id"] = IdentityTestHost.WebClientId,
            ["response_type"] = "code",
            ["response_mode"] = "query",
            ["scope"] = scope,
            ["state"] = state,
        };
        if (redirectUri is not null)
        {
            parameters["redirect_uri"] = redirectUri;
        }

        if (!string.IsNullOrEmpty(codeChallenge))
        {
            parameters["code_challenge"] = codeChallenge;
        }

        if (!string.IsNullOrEmpty(codeChallengeMethod))
        {
            parameters["code_challenge_method"] = codeChallengeMethod;
        }

        if (!string.IsNullOrEmpty(prompt))
        {
            parameters["prompt"] = prompt;
        }

        return QueryHelpers.AddQueryString("/v1/connect/authorize", parameters);
    }

    public static AuthenticationHeaderValue BasicAuth(string clientId, string clientSecret)
    {
        var encoded = Convert.ToBase64String(
            Encoding.UTF8.GetBytes($"{Uri.EscapeDataString(clientId)}:{Uri.EscapeDataString(clientSecret)}"));
        return new AuthenticationHeaderValue("Basic", encoded);
    }

    public static Dictionary<string, string> ExtractCookieValues(HttpResponseMessage response)
    {
        var cookies = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!response.Headers.TryGetValues("Set-Cookie", out var values))
        {
            return cookies;
        }

        foreach (var header in values)
        {
            var firstSegment = header.Split(';', 2)[0];
            var eq = firstSegment.IndexOf('=', StringComparison.Ordinal);
            if (eq > 0)
            {
                cookies[firstSegment[..eq].Trim()] = firstSegment[(eq + 1)..].Trim();
            }
        }

        return cookies;
    }

    public static void ApplyCookies(HttpRequestMessage request, IDictionary<string, string> cookies)
    {
        if (cookies.Count == 0)
        {
            return;
        }

        var header = string.Join("; ", cookies.Select(static pair => $"{pair.Key}={pair.Value}"));
        request.Headers.Add("Cookie", header);
    }

    public static JsonDocument DecodeJwtPayload(string jwt)
    {
        var parts = jwt.Split('.');
        Assert.Equal(3, parts.Length);
        return JsonDocument.Parse(WebEncoders.Base64UrlDecode(parts[1]));
    }

    public static JsonDocument DecodeJwtHeader(string jwt)
    {
        var parts = jwt.Split('.');
        Assert.Equal(3, parts.Length);
        return JsonDocument.Parse(WebEncoders.Base64UrlDecode(parts[0]));
    }

    public static async Task<CompletedSignIn> CompleteSignInFlowAsync(
        HttpClient apiClient,
        HttpClient standInHttp,
        string webClientSecret,
        string scope = "openid profile offline_access api",
        string? prompt = null,
        CancellationToken cancellationToken = default)
    {
        var (verifier, challenge) = CreatePkceS256();
        var state = Guid.NewGuid().ToString("N");
        var authorizeUrl = BuildAuthorizeUrl(challenge, state, scope: scope, prompt: prompt);
        var cookieJar = new Dictionary<string, string>(StringComparer.Ordinal);

        var (code, signInSetCookie) = await RunAuthorizeAndGitHubCallbackAsync(
            apiClient, standInHttp, authorizeUrl, state, cookieJar, cancellationToken).ConfigureAwait(false);

        return await ExchangeCodeForTokensAsync(
            apiClient, code, verifier, webClientSecret, signInSetCookie, cookieJar, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<(string Code, string SignInCookieHeader)> RunAuthorizeAndGitHubCallbackAsync(
        HttpClient apiClient,
        HttpClient standInHttp,
        string authorizeUrl,
        string state,
        Dictionary<string, string> cookieJar,
        CancellationToken cancellationToken)
    {
        using var authorizeResponse = await apiClient.GetAsync(authorizeUrl, cancellationToken).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.Redirect, authorizeResponse.StatusCode);
        MergeCookies(cookieJar, authorizeResponse);

        using var standInResponse = await standInHttp.GetAsync(authorizeResponse.Headers.Location!, cancellationToken).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.Redirect, standInResponse.StatusCode);

        using var callbackRequest = new HttpRequestMessage(HttpMethod.Get, standInResponse.Headers.Location!.PathAndQuery);
        ApplyCookies(callbackRequest, cookieJar);
        using var callbackResponse = await apiClient.SendAsync(callbackRequest, cancellationToken).ConfigureAwait(false);
        if (callbackResponse.StatusCode != HttpStatusCode.Redirect)
        {
            var body = await callbackResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            Assert.Fail($"Expected 302 from GitHub callback, got {(int)callbackResponse.StatusCode}: {body}");
        }
        var signInSetCookie = callbackResponse.Headers.TryGetValues("Set-Cookie", out var rawCookies)
            ? rawCookies.FirstOrDefault(c => c.StartsWith(IdentityOptions.SignInCookieName + "=", StringComparison.Ordinal))
            : null;
        Assert.NotNull(signInSetCookie);
        MergeCookies(cookieJar, callbackResponse);

        using var resumeRequest = new HttpRequestMessage(HttpMethod.Get, callbackResponse.Headers.Location!.OriginalString);
        ApplyCookies(resumeRequest, cookieJar);
        using var resumeResponse = await apiClient.SendAsync(resumeRequest, cancellationToken).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.Redirect, resumeResponse.StatusCode);

        var bffCallback = resumeResponse.Headers.Location!;
        Assert.StartsWith(IdentityTestHost.RedirectUri, bffCallback.AbsoluteUri, StringComparison.Ordinal);
        var bffQuery = QueryHelpers.ParseQuery(bffCallback.Query);
        Assert.Equal(state, bffQuery["state"].ToString());
        var code = bffQuery["code"].ToString();
        Assert.False(string.IsNullOrWhiteSpace(code));
        return (code, signInSetCookie);
    }

    private static async Task<CompletedSignIn> ExchangeCodeForTokensAsync(
        HttpClient apiClient,
        string code,
        string verifier,
        string webClientSecret,
        string signInSetCookie,
        Dictionary<string, string> cookieJar,
        CancellationToken cancellationToken)
    {
        using var tokenRequest = new HttpRequestMessage(HttpMethod.Post, "/v1/connect/token");
        tokenRequest.Headers.Authorization = BasicAuth(IdentityTestHost.WebClientId, webClientSecret);
        tokenRequest.Content = new FormUrlEncodedContent(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = IdentityTestHost.RedirectUri,
            ["code_verifier"] = verifier,
        });
        using var tokenResponse = await apiClient.SendAsync(tokenRequest, cancellationToken).ConfigureAwait(false);
        var tokenPayload = await tokenResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.OK, tokenResponse.StatusCode);

        using var tokenJson = JsonDocument.Parse(tokenPayload);
        var root = tokenJson.RootElement;
        return new CompletedSignIn(
            AuthorizationCode: code,
            AccessToken: root.GetProperty("access_token").GetString()!,
            IdToken: root.TryGetProperty("id_token", out var idProp) ? idProp.GetString() : null,
            RefreshToken: root.TryGetProperty("refresh_token", out var refProp) ? refProp.GetString() : null,
            SignInSetCookieHeader: signInSetCookie,
            Cookies: cookieJar);
    }

    public static void MergeCookies(IDictionary<string, string> jar, HttpResponseMessage response)
    {
        foreach (var pair in ExtractCookieValues(response))
        {
            if (string.IsNullOrEmpty(pair.Value))
            {
                jar.Remove(pair.Key);
            }
            else
            {
                jar[pair.Key] = pair.Value;
            }
        }
    }

    public static void MapTestReturnUrlChallengeEndpoint(IApplicationBuilder app)
    {
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.Equals("/test-support/challenge-return-url", StringComparison.Ordinal))
            {
                var returnUrl = context.Request.Query["returnUrl"].ToString();
                var properties = new AuthenticationProperties
                {
                    RedirectUri = returnUrl,
                    Items =
                    {
                        [OpenIddictClientAspNetCoreConstants.Properties.ProviderName] = IdentityOptions.GitHubProviderName,
                    },
                };
                await context.ChallengeAsync(OpenIddictClientAspNetCoreDefaults.AuthenticationScheme, properties)
                    .ConfigureAwait(false);
                return;
            }

            await next(context).ConfigureAwait(false);
        });
    }
}
