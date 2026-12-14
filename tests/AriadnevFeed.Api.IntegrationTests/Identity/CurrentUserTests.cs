using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using AriadnevFeed.Api.Hypermedia;
using AriadnevFeed.Infrastructure.Identity;
using AriadnevFeed.Tests.GitHubStandIn;
using AriadnevFeed.Tests.Support;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AriadnevFeed.Api.IntegrationTests.Identity;

public sealed class CurrentUserTests(PlatformContainers platform) : IClassFixture<PlatformContainers>
{
    [Fact]
    public async Task ReturnsAuthenticatedUserWithPrivateNoStoreVaryAuthorizationAndHalNegotiation()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await IdentityTestHost.CreateAsync(platform, cancellationToken: token);
        host.StandIn.State.CurrentUser = new GitHubStandInUser(
            Id: 912345,
            Login: "current-user-member",
            Name: "Current User Member",
            AvatarUrl: "https://avatars.githubusercontent.com/u/912345?v=4");

        using var apiClient = host.CreateApiClient();
        using var standInHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });

        var signIn = await OAuthTestHelpers.CompleteSignInFlowAsync(
            apiClient,
            standInHttp,
            host.WebClientSecret,
            cancellationToken: token);

        using var idPayload = OAuthTestHelpers.DecodeJwtPayload(signIn.IdToken!);
        var expectedSub = idPayload.RootElement.GetProperty("sub").GetString()!;

        using var formsRequest = new HttpRequestMessage(HttpMethod.Get, "/v1/me");
        formsRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", signIn.AccessToken);
        formsRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(HalNegotiation.HalForms));
        formsRequest.Headers.TryAddWithoutValidation("If-None-Match", "*");
        using var formsResponse = await apiClient.SendAsync(formsRequest, token);

        Assert.Equal(HttpStatusCode.OK, formsResponse.StatusCode);
        Assert.Equal(HalNegotiation.HalForms, formsResponse.Content.Headers.ContentType?.MediaType);
        AssertPrivateNoStore(formsResponse);
        Assert.Null(formsResponse.Headers.ETag);
        Assert.Contains("Authorization", formsResponse.Headers.Vary, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Accept", formsResponse.Headers.Vary, StringComparer.OrdinalIgnoreCase);

        using var body = JsonDocument.Parse(await formsResponse.Content.ReadAsStringAsync(token));
        var root = body.RootElement;
        Assert.Equal(expectedSub, root.GetProperty("id").GetString());
        Assert.Equal("Current User Member", root.GetProperty("displayName").GetString());
        Assert.Equal("current-user-member", root.GetProperty("githubLogin").GetString());
        Assert.Equal("https://avatars.githubusercontent.com/u/912345?v=4", root.GetProperty("avatarUrl").GetString());
        Assert.Equal("/v1/me", root.GetProperty("_links").GetProperty("self").GetProperty("href").GetString());
        Assert.False(root.TryGetProperty("_templates", out _));

        using var halRequest = new HttpRequestMessage(HttpMethod.Get, "/v1/me");
        halRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", signIn.AccessToken);
        halRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(HalNegotiation.Hal));
        using var halResponse = await apiClient.SendAsync(halRequest, token);

        Assert.Equal(HttpStatusCode.OK, halResponse.StatusCode);
        Assert.Equal(HalNegotiation.Hal, halResponse.Content.Headers.ContentType?.MediaType);
        AssertPrivateNoStore(halResponse);

        using var unacceptableRequest = new HttpRequestMessage(HttpMethod.Get, "/v1/me");
        unacceptableRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", signIn.AccessToken);
        unacceptableRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html"));
        using var unacceptableResponse = await apiClient.SendAsync(unacceptableRequest, token);

        Assert.Equal(HttpStatusCode.NotAcceptable, unacceptableResponse.StatusCode);
        Assert.Equal(Problems.MediaType, unacceptableResponse.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task ReturnsTheRolesTheAccountHoldsInOrdinalOrder()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await IdentityTestHost.CreateAsync(platform, cancellationToken: token);
        host.StandIn.State.CurrentUser = new GitHubStandInUser(
            Id: 912348,
            Login: "role-holder",
            Name: "Role Holder",
            AvatarUrl: null);

        using var apiClient = host.CreateApiClient();
        using var standInHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });

        var signIn = await OAuthTestHelpers.CompleteSignInFlowAsync(
            apiClient,
            standInHttp,
            host.WebClientSecret,
            cancellationToken: token);
        using var idPayload = OAuthTestHelpers.DecodeJwtPayload(signIn.IdToken!);
        var userId = Guid.Parse(idPayload.RootElement.GetProperty("sub").GetString()!);

        using (var before = await GetCurrentUserAsync(apiClient, signIn.AccessToken!, token))
        {
            AssertHoldsNoRole(before.RootElement);
        }

        using (var scope = host.Factory.Services.CreateScope())
        {
            var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = await users.FindByIdAsync(userId.ToString("D"));
            Assert.NotNull(user);
            foreach (var role in new[] { "moderator", "admin" })
            {
                if (!await roles.RoleExistsAsync(role))
                {
                    Assert.True((await roles.CreateAsync(new IdentityRole<Guid>(role) { Id = Guid.CreateVersion7() })).Succeeded);
                }

                Assert.True((await users.AddToRoleAsync(user, role)).Succeeded);
            }
        }

        using var body = await GetCurrentUserAsync(apiClient, signIn.AccessToken!, token);
        var held = body.RootElement.GetProperty("roles").EnumerateArray().Select(static role => role.GetString()).ToArray();
        Assert.Equal(["admin", "moderator"], held);
    }

    [Fact]
    public async Task RejectsMissingTokenSignInCookieOnlyAndMissingApiScope()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await IdentityTestHost.CreateAsync(platform, cancellationToken: token);
        host.StandIn.State.CurrentUser = new GitHubStandInUser(
            Id: 912346,
            Login: "scoped-member",
            Name: "Scoped Member",
            AvatarUrl: null);

        using var apiClient = host.CreateApiClient();
        using var standInHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });

        using var unauthenticatedRequest = new HttpRequestMessage(HttpMethod.Get, "/v1/me");
        unauthenticatedRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(HalNegotiation.HalForms));
        using var unauthenticatedResponse = await apiClient.SendAsync(unauthenticatedRequest, token);
        AssertUnauthorizedBearer(unauthenticatedResponse);

        var noApiScopeSignIn = await OAuthTestHelpers.CompleteSignInFlowAsync(
            apiClient,
            standInHttp,
            host.WebClientSecret,
            scope: "openid profile",
            cancellationToken: token);

        using var noScopeRequest = new HttpRequestMessage(HttpMethod.Get, "/v1/me");
        noScopeRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", noApiScopeSignIn.AccessToken);
        noScopeRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(HalNegotiation.HalForms));
        using var noScopeResponse = await apiClient.SendAsync(noScopeRequest, token);
        Assert.Equal(HttpStatusCode.Forbidden, noScopeResponse.StatusCode);
        Assert.Equal(Problems.MediaType, noScopeResponse.Content.Headers.ContentType?.MediaType);

        using var cookieOnlyRequest = new HttpRequestMessage(HttpMethod.Get, "/v1/me");
        OAuthTestHelpers.ApplyCookies(cookieOnlyRequest, noApiScopeSignIn.Cookies);
        cookieOnlyRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(HalNegotiation.HalForms));
        using var cookieOnlyResponse = await apiClient.SendAsync(cookieOnlyRequest, token);
        AssertUnauthorizedBearer(cookieOnlyResponse);
    }

    [Fact]
    public async Task RejectsTokenForDeletedUserWithInvalidTokenChallenge()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await IdentityTestHost.CreateAsync(platform, cancellationToken: token);
        host.StandIn.State.CurrentUser = new GitHubStandInUser(
            Id: 912347,
            Login: "deleted-member",
            Name: "Deleted Member",
            AvatarUrl: null);

        using var apiClient = host.CreateApiClient();
        using var standInHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });

        var signIn = await OAuthTestHelpers.CompleteSignInFlowAsync(
            apiClient,
            standInHttp,
            host.WebClientSecret,
            cancellationToken: token);
        using var idPayload = OAuthTestHelpers.DecodeJwtPayload(signIn.IdToken!);
        var userId = Guid.Parse(idPayload.RootElement.GetProperty("sub").GetString()!);

        using (var scope = host.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            var user = await db.Users.SingleAsync(u => u.Id == userId, token);
            db.Users.Remove(user);
            await db.SaveChangesAsync(token);
        }

        using var deletedUserRequest = new HttpRequestMessage(HttpMethod.Get, "/v1/me");
        deletedUserRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", signIn.AccessToken);
        deletedUserRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(HalNegotiation.HalForms));
        using var deletedUserResponse = await apiClient.SendAsync(deletedUserRequest, token);

        AssertUnauthorizedBearer(deletedUserResponse);
        AssertPrivateNoStore(deletedUserResponse);
        Assert.Contains("Authorization", deletedUserResponse.Headers.Vary, StringComparer.OrdinalIgnoreCase);
        var wwwAuth = string.Join(", ", deletedUserResponse.Headers.WwwAuthenticate.Select(static h => h.ToString()));
        Assert.Contains("error=\"invalid_token\"", wwwAuth, StringComparison.Ordinal);
    }

    private static async Task<JsonDocument> GetCurrentUserAsync(
        HttpClient apiClient,
        string accessToken,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/me");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(HalNegotiation.HalForms));
        using var response = await apiClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
    }

    private static void AssertHoldsNoRole(JsonElement user)
    {
        var roles = user.GetProperty("roles");
        Assert.Equal(JsonValueKind.Array, roles.ValueKind);
        Assert.Equal(0, roles.GetArrayLength());
    }

    private static void AssertPrivateNoStore(HttpResponseMessage response)
    {
        Assert.NotNull(response.Headers.CacheControl);
        Assert.True(response.Headers.CacheControl.Private);
        Assert.True(response.Headers.CacheControl.NoStore);
        Assert.False(response.Headers.CacheControl.Public);
    }

    private static void AssertUnauthorizedBearer(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(Problems.MediaType, response.Content.Headers.ContentType?.MediaType);
        Assert.Contains(
            response.Headers.WwwAuthenticate,
            static header => string.Equals(header.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase));
    }
}
