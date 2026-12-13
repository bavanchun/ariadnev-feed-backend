using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using AriadnevFeed.Api.Hypermedia;
using AriadnevFeed.Api.Identity;
using AriadnevFeed.AppHost;
using AriadnevFeed.Tests.GitHubStandIn;
using AriadnevFeed.Tests.Support;
using Xunit;

namespace AriadnevFeed.Api.IntegrationTests.Identity;

public sealed class DevelopmentAdminGrantTests(PlatformContainers platform) : IClassFixture<PlatformContainers>
{
    private static readonly string AdminIdKey = IdentityOptions.DevelopmentAdminGitHubIdsKey + ":0";

    [Fact]
    public void TheAppHostListsTheStandInDevelopmentAdmin() =>
        Assert.Equal(StandInOptions.DevelopmentAdminGitHubId, GitHubStandInUser.DefaultDevelopmentAdmin.Id);

    [Fact]
    public async Task GivesTheListedStandInAccountTheAdminRoleOnceAndLogsIt()
    {
        var token = TestContext.Current.CancellationToken;
        var admin = GitHubStandInUser.DefaultDevelopmentAdmin;
        await using var host = await IdentityTestHost.CreateAsync(
            platform,
            new Dictionary<string, string?>(StringComparer.Ordinal) { [AdminIdKey] = admin.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) },
            cancellationToken: token);
        host.StandIn.State.CurrentUser = admin;

        Assert.Equal(["admin"], await SignInAndReadRolesAsync(host, token));
        Assert.Equal(["admin"], await SignInAndReadRolesAsync(host, token));

        var grants = host.LogCapture.Messages.Count(static message =>
            message.Contains("Gave the admin role to development user", StringComparison.Ordinal));
        Assert.Equal(1, grants);
    }

    [Fact]
    public async Task LeavesAnAccountThatIsNotListedAMember()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await IdentityTestHost.CreateAsync(
            platform,
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [AdminIdKey] = GitHubStandInUser.DefaultDevelopmentAdmin.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            },
            cancellationToken: token);
        host.StandIn.State.CurrentUser = GitHubStandInUser.DefaultDevelopmentMember;

        Assert.Empty(await SignInAndReadRolesAsync(host, token));
    }

    [Fact]
    public async Task RefusesToStartWhenTheListIsSetWithoutTheStandIn()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await IdentityTestHost.CreateAsync(
            platform,
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [AdminIdKey] = "900002",
                ["Identity:GitHub:UserInformationEndpoint"] = null,
            },
            cancellationToken: token);

        var error = Assert.Throws<InvalidOperationException>(() => host.CreateApiClient());
        Assert.Contains(IdentityOptions.DevelopmentAdminGitHubIdsKey, error.Message, StringComparison.Ordinal);
        Assert.Contains("stand-in", error.Message, StringComparison.Ordinal);
    }

    private static async Task<string?[]> SignInAndReadRolesAsync(IdentityTestHost host, CancellationToken token)
    {
        using var apiClient = host.CreateApiClient();
        using var standInHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        var signIn = await OAuthTestHelpers.CompleteSignInFlowAsync(
            apiClient,
            standInHttp,
            host.WebClientSecret,
            cancellationToken: token).ConfigureAwait(false);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/me");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", signIn.AccessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(HalNegotiation.HalForms));
        using var response = await apiClient.SendAsync(request, token).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
        return [.. body.RootElement.GetProperty("roles").EnumerateArray().Select(static role => role.GetString())];
    }
}
