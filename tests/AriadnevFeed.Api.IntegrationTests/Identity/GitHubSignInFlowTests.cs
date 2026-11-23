using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using AriadnevFeed.Application;
using AriadnevFeed.Application.Identity;
using AriadnevFeed.Infrastructure.Identity;
using AriadnevFeed.Tests.GitHubStandIn;
using AriadnevFeed.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AriadnevFeed.Api.IntegrationTests.Identity;

public sealed class GitHubSignInFlowTests(PlatformContainers platform) : IClassFixture<PlatformContainers>
{
    [Fact]
    public async Task CompletesFullSignInUserInfoRefreshRotationRevocationAndLogPrivacyCheck()
    {
        var token = TestContext.Current.CancellationToken;
        var extraSettings = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Identity:RefreshTokenReuseLeeway"] = "00:00:00.200",
        };
        await using var host = await IdentityTestHost.CreateAsync(platform, extraSettings, cancellationToken: token);
        host.StandIn.State.CurrentUser = new GitHubStandInUser(
            Id: 778899,
            Login: "dev-member-one",
            Name: "Dev Member One",
            AvatarUrl: "https://avatars.githubusercontent.com/u/778899?v=4");

        using var apiClient = host.CreateApiClient();
        using var standInHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });

        var signIn = await OAuthTestHelpers.CompleteSignInFlowAsync(
            apiClient,
            standInHttp,
            host.WebClientSecret,
            cancellationToken: token);

        AssertSignInCookieAttributes(signIn.SignInSetCookieHeader);
        Assert.All(host.StandIn.State.RequestedScopes, static requested => Assert.True(string.IsNullOrEmpty(requested)));

        Assert.NotNull(signIn.IdToken);
        Assert.NotNull(signIn.RefreshToken);
        AssertIdTokenClaims(signIn.IdToken, "Dev Member One", "dev-member-one", "https://avatars.githubusercontent.com/u/778899?v=4", out var subjectId);
        await AssertUserInfoAsync(apiClient, signIn.AccessToken, subjectId, "Dev Member One", "dev-member-one", "https://avatars.githubusercontent.com/u/778899?v=4", token);

        // Refresh rotates to a new refresh token; old refresh token rejected after leeway
        var refreshed = await VerifyRefreshRotationAndRevocationAsync(apiClient, standInHttp, host.WebClientSecret, signIn.RefreshToken, token);

        AssertLogsContainNoSecretsOrProfileData(
            host.LogCapture.Messages,
            signIn.AuthorizationCode,
            signIn.AccessToken,
            signIn.IdToken,
            signIn.RefreshToken,
            refreshed.RefreshToken,
            host.WebClientSecret,
            host.GitHubClientSecret,
            "dev-member-one",
            "Dev Member One",
            "avatars.githubusercontent.com/u/778899");
    }

    private static async Task<(string AccessToken, string RefreshToken)> VerifyRefreshRotationAndRevocationAsync(
        HttpClient apiClient,
        HttpClient standInHttp,
        string webClientSecret,
        string initialRefreshToken,
        CancellationToken token)
    {
        var refreshed = await RefreshTokensAsync(apiClient, webClientSecret, initialRefreshToken, token).ConfigureAwait(false);
        Assert.NotEqual(initialRefreshToken, refreshed.RefreshToken, StringComparer.Ordinal);

        await Task.Delay(TimeSpan.FromMilliseconds(350), token).ConfigureAwait(false);
        using var replayResponse = await SendRefreshAsync(apiClient, webClientSecret, initialRefreshToken, token).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.BadRequest, replayResponse.StatusCode);

        var secondSignIn = await OAuthTestHelpers.CompleteSignInFlowAsync(
            apiClient,
            standInHttp,
            webClientSecret,
            prompt: "login",
            cancellationToken: token).ConfigureAwait(false);
        Assert.NotNull(secondSignIn.RefreshToken);

        await RevokeTokenAsync(apiClient, webClientSecret, secondSignIn.RefreshToken, token).ConfigureAwait(false);
        using var afterRevoke = await SendRefreshAsync(apiClient, webClientSecret, secondSignIn.RefreshToken, token).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.BadRequest, afterRevoke.StatusCode);
        return refreshed;
    }

    [Fact]
    public async Task SecondSignInWithSameGitHubIdAndRenamedLoginUpdatesSingleUser()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await IdentityTestHost.CreateAsync(platform, cancellationToken: token);
        const long gitHubId = 889900;
        host.StandIn.State.CurrentUser = new GitHubStandInUser(
            Id: gitHubId,
            Login: "original-login",
            Name: "Original Name",
            AvatarUrl: null);

        using var apiClient = host.CreateApiClient();
        using var standInHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });

        var first = await OAuthTestHelpers.CompleteSignInFlowAsync(apiClient, standInHttp, host.WebClientSecret, cancellationToken: token);
        AssertIdTokenClaims(first.IdToken!, "Original Name", "original-login", null, out var firstSubject);

        host.StandIn.State.CurrentUser = new GitHubStandInUser(
            Id: gitHubId,
            Login: "renamed-login",
            Name: "Renamed Member",
            AvatarUrl: "https://avatars.githubusercontent.com/u/889900?v=4");

        var second = await OAuthTestHelpers.CompleteSignInFlowAsync(
            apiClient,
            standInHttp,
            host.WebClientSecret,
            prompt: "login",
            cancellationToken: token);
        AssertIdTokenClaims(second.IdToken!, "Renamed Member", "renamed-login", "https://avatars.githubusercontent.com/u/889900?v=4", out var secondSubject);

        Assert.Equal(firstSubject, secondSubject);

        using var scope = host.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var matchingLogins = await db.UserLogins
            .CountAsync(l => l.LoginProvider == "GitHub" && l.ProviderKey == "889900", token);
        Assert.Equal(1, matchingLogins);
    }

    [Fact]
    public async Task ConcurrentFirstSignInsForSameGitHubAccountSucceedWithoutErrorsAndCreateSingleUser()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await IdentityTestHost.CreateAsync(platform, cancellationToken: token);
        var services = host.Factory.Services;

        const long concurrentCommandGitHubId = 998877;
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var now = DateTimeOffset.UtcNow;

        var commandTasks = Enumerable.Range(0, 6).Select(index => Task.Run(async () =>
        {
            await startGate.Task.ConfigureAwait(false);
            var scope = services.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var dispatcher = scope.ServiceProvider.GetRequiredService<Dispatcher>();
                await dispatcher.SendAsync(
                    new LinkGitHubAccount(
                        concurrentCommandGitHubId,
                        "concurrent-member",
                        "Concurrent Member",
                        "https://avatars.githubusercontent.com/u/998877?v=4",
                        now.AddMilliseconds(index)),
                    token).ConfigureAwait(false);
            }
        }, token)).ToArray();

        startGate.SetResult();
        await Task.WhenAll(commandTasks);

        using (var scope = host.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            var logins = await db.UserLogins
                .CountAsync(l => l.LoginProvider == "GitHub" && l.ProviderKey == "998877", token);
            var users = await db.Users.CountAsync(u => u.UserName == "github_998877", token);
            Assert.Equal(1, logins);
            Assert.Equal(1, users);
        }

        const long concurrentFlowGitHubId = 998878;
        host.StandIn.State.CurrentUser = new GitHubStandInUser(
            Id: concurrentFlowGitHubId,
            Login: "concurrent-flow-member",
            Name: "Concurrent Flow Member",
            AvatarUrl: "https://avatars.githubusercontent.com/u/998878?v=4");

        using var apiClientA = host.CreateApiClient();
        using var apiClientB = host.CreateApiClient();
        using var standInHttpA = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        using var standInHttpB = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });

        var flows = await Task.WhenAll(
            OAuthTestHelpers.CompleteSignInFlowAsync(apiClientA, standInHttpA, host.WebClientSecret, cancellationToken: token),
            OAuthTestHelpers.CompleteSignInFlowAsync(apiClientB, standInHttpB, host.WebClientSecret, cancellationToken: token));

        AssertIdTokenClaims(flows[0].IdToken!, "Concurrent Flow Member", "concurrent-flow-member", "https://avatars.githubusercontent.com/u/998878?v=4", out var subjectA);
        AssertIdTokenClaims(flows[1].IdToken!, "Concurrent Flow Member", "concurrent-flow-member", "https://avatars.githubusercontent.com/u/998878?v=4", out var subjectB);
        Assert.Equal(subjectA, subjectB);
    }

    private static void AssertSignInCookieAttributes(string setCookieHeader)
    {
        Assert.StartsWith("__Host-ariadnev-signin=", setCookieHeader, StringComparison.Ordinal);
        Assert.Contains("httponly", setCookieHeader, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", setCookieHeader, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", setCookieHeader, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/", setCookieHeader, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("expires=", setCookieHeader, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("max-age=", setCookieHeader, StringComparison.OrdinalIgnoreCase);
    }

    private static void AssertIdTokenClaims(
        string idToken,
        string expectedName,
        string expectedLogin,
        string? expectedPicture,
        out Guid subjectId)
    {
        using var header = OAuthTestHelpers.DecodeJwtHeader(idToken);
        Assert.Equal("RS256", header.RootElement.GetProperty("alg").GetString());

        using var payload = OAuthTestHelpers.DecodeJwtPayload(idToken);
        var root = payload.RootElement;
        Assert.Equal(IdentityTestHost.Issuer, root.GetProperty("iss").GetString());
        Assert.True(Guid.TryParse(root.GetProperty("sub").GetString(), out subjectId));
        Assert.Equal(expectedName, root.GetProperty("name").GetString());
        Assert.Equal(expectedLogin, root.GetProperty("preferred_username").GetString());
        Assert.False(root.TryGetProperty("email", out _));
        if (expectedPicture is null)
        {
            Assert.False(root.TryGetProperty("picture", out _));
        }
        else
        {
            Assert.Equal(expectedPicture, root.GetProperty("picture").GetString());
        }
    }

    private static async Task AssertUserInfoAsync(
        HttpClient apiClient,
        string accessToken,
        Guid expectedSubject,
        string expectedName,
        string expectedLogin,
        string? expectedPicture,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/connect/userinfo");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await apiClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        var root = doc.RootElement;
        Assert.Equal(expectedSubject.ToString("D"), root.GetProperty("sub").GetString());
        Assert.Equal(expectedName, root.GetProperty("name").GetString());
        Assert.Equal(expectedLogin, root.GetProperty("preferred_username").GetString());
        Assert.False(root.TryGetProperty("email", out _));
        if (expectedPicture is not null)
        {
            Assert.Equal(expectedPicture, root.GetProperty("picture").GetString());
        }
    }

    private static async Task<(string AccessToken, string RefreshToken)> RefreshTokensAsync(
        HttpClient apiClient,
        string clientSecret,
        string refreshToken,
        CancellationToken cancellationToken)
    {
        using var response = await SendRefreshAsync(apiClient, clientSecret, refreshToken, cancellationToken).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        return (
            doc.RootElement.GetProperty("access_token").GetString()!,
            doc.RootElement.GetProperty("refresh_token").GetString()!);
    }

    private static Task<HttpResponseMessage> SendRefreshAsync(
        HttpClient apiClient,
        string clientSecret,
        string refreshToken,
        CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/connect/token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = refreshToken,
            }),
        };
        request.Headers.Authorization = OAuthTestHelpers.BasicAuth(IdentityTestHost.WebClientId, clientSecret);
        return apiClient.SendAsync(request, cancellationToken);
    }

    private static async Task RevokeTokenAsync(
        HttpClient apiClient,
        string clientSecret,
        string tokenToRevoke,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/connect/revoke")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["token"] = tokenToRevoke,
                ["token_type_hint"] = "refresh_token",
            }),
        };
        request.Headers.Authorization = OAuthTestHelpers.BasicAuth(IdentityTestHost.WebClientId, clientSecret);
        using var response = await apiClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static void AssertLogsContainNoSecretsOrProfileData(
        IReadOnlyList<string> logs,
        params string[] forbiddenValues)
    {
        var combined = string.Join('\n', logs);
        foreach (var forbidden in forbiddenValues)
        {
            Assert.DoesNotContain(forbidden, combined, StringComparison.Ordinal);
        }
    }
}
