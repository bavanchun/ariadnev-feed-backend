using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using AriadnevFeed.Tests.GitHubStandIn;
using Microsoft.AspNetCore.WebUtilities;
using Xunit;

namespace AriadnevFeed.Api.IntegrationTests.Identity;

public sealed class GitHubStandInChooserTests
{
    private const string ClientId = "chooser-client";
    private const string ClientSecret = "chooser-secret";
    private const string RedirectUri = "http://localhost:18081/v1/connect/github/callback";

    [Fact]
    public async Task SignsInTheDefaultMemberStraightAwayWhenNotAskedToOfferTheAdmin()
    {
        var token = TestContext.Current.CancellationToken;
        await using var standIn = await GitHubStandInServer.StartAsync(ClientId, ClientSecret, token);
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });

        using var authorize = await http.GetAsync(AuthorizeUrl(standIn), token);
        Assert.Equal(HttpStatusCode.Redirect, authorize.StatusCode);

        var user = await RedeemAsync(http, standIn, authorize, token);
        Assert.Equal(GitHubStandInUser.DefaultDevelopmentMember.Login, user);
    }

    [Theory]
    [InlineData("member", "ariadnev-dev")]
    [InlineData("admin", "ariadnev-dev-admin")]
    public async Task OffersTheMemberAndTheAdminAndSignsInTheChosenAccount(string account, string expectedLogin)
    {
        var token = TestContext.Current.CancellationToken;
        await using var standIn = await GitHubStandInServer.StartAsync(ClientId, ClientSecret, token);
        standIn.State.OfferAdmin = true;
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });

        using var page = await http.GetAsync(AuthorizeUrl(standIn), token);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("text/html", page.Content.Headers.ContentType?.MediaType);
        var html = await page.Content.ReadAsStringAsync(token);
        Assert.Contains("value=\"member\"", html, StringComparison.Ordinal);
        Assert.Contains("value=\"admin\"", html, StringComparison.Ordinal);

        using var choice = await http.PostAsync(
            standIn.AuthorizationEndpoint,
            new FormUrlEncodedContent(ChoiceForm(account)),
            token);
        Assert.Equal(HttpStatusCode.Redirect, choice.StatusCode);
        var parameters = QueryHelpers.ParseQuery(choice.Headers.Location!.Query);
        Assert.Equal("chooser-state", parameters["state"].ToString());

        Assert.Equal(expectedLogin, await RedeemAsync(http, standIn, choice, token));
    }

    [Fact]
    public async Task RefusesAnUnknownAccountAndAForeignRedirect()
    {
        var token = TestContext.Current.CancellationToken;
        await using var standIn = await GitHubStandInServer.StartAsync(ClientId, ClientSecret, token);
        standIn.State.OfferAdmin = true;
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });

        using var unknown = await http.PostAsync(
            standIn.AuthorizationEndpoint,
            new FormUrlEncodedContent(ChoiceForm("owner")),
            token);
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);

        var foreign = ChoiceForm("admin");
        foreign["redirect_uri"] = "https://attacker.example/callback";
        using var redirect = await http.PostAsync(standIn.AuthorizationEndpoint, new FormUrlEncodedContent(foreign), token);
        Assert.Equal(HttpStatusCode.BadRequest, redirect.StatusCode);
    }

    [Fact]
    public async Task DoesNotAcceptAChoiceWhenNotAskedToOfferTheAdmin()
    {
        var token = TestContext.Current.CancellationToken;
        await using var standIn = await GitHubStandInServer.StartAsync(ClientId, ClientSecret, token);
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });

        using var choice = await http.PostAsync(
            standIn.AuthorizationEndpoint,
            new FormUrlEncodedContent(ChoiceForm("admin")),
            token);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, choice.StatusCode);
    }

    private static Dictionary<string, string> ChoiceForm(string account) => new(StringComparer.Ordinal)
    {
        ["client_id"] = ClientId,
        ["redirect_uri"] = RedirectUri,
        ["state"] = "chooser-state",
        ["account"] = account,
    };

    private static string AuthorizeUrl(GitHubStandInServer standIn) =>
        QueryHelpers.AddQueryString(standIn.AuthorizationEndpoint.AbsoluteUri, new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["client_id"] = ClientId,
            ["redirect_uri"] = RedirectUri,
            ["state"] = "chooser-state",
            ["scope"] = "read:user",
        });

    private static async Task<string?> RedeemAsync(
        HttpClient http,
        GitHubStandInServer standIn,
        HttpResponseMessage redirect,
        CancellationToken token)
    {
        var code = QueryHelpers.ParseQuery(redirect.Headers.Location!.Query)["code"].ToString();
        using var exchange = await http.PostAsync(
            standIn.TokenEndpoint,
            new FormUrlEncodedContent(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["client_id"] = ClientId,
                ["client_secret"] = ClientSecret,
                ["code"] = code,
                ["redirect_uri"] = RedirectUri,
            }),
            token).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.OK, exchange.StatusCode);
        using var tokenBody = JsonDocument.Parse(await exchange.Content.ReadAsStringAsync(token).ConfigureAwait(false));
        var accessToken = tokenBody.RootElement.GetProperty("access_token").GetString();

        using var request = new HttpRequestMessage(HttpMethod.Get, standIn.UserInformationEndpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var user = await http.SendAsync(request, token).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.OK, user.StatusCode);
        using var userBody = JsonDocument.Parse(await user.Content.ReadAsStringAsync(token).ConfigureAwait(false));
        return userBody.RootElement.GetProperty("login").GetString();
    }
}
