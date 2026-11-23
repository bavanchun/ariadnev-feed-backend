using System.Net;
using System.Text.Json;
using AriadnevFeed.Tests.Support;
using Xunit;

namespace AriadnevFeed.Api.IntegrationTests.Identity;

public sealed class OpenIddictDiscoveryTests(PlatformContainers platform) : IClassFixture<PlatformContainers>
{
    [Fact]
    public async Task DiscoveryDocumentMatchesContractHandshakeItemByItem()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await IdentityTestHost.CreateAsync(platform, cancellationToken: token);
        using var client = host.CreateApiClient();

        using var discoveryResponse = await client.GetAsync("/v1/.well-known/openid-configuration", token);
        Assert.Equal(HttpStatusCode.OK, discoveryResponse.StatusCode);

        using var document = JsonDocument.Parse(await discoveryResponse.Content.ReadAsStringAsync(token));
        var root = document.RootElement;

        Assert.Equal("http://localhost:18081/v1/", root.GetProperty("issuer").GetString());
        Assert.Equal("http://localhost:18081/v1/.well-known/jwks", root.GetProperty("jwks_uri").GetString());
        Assert.Equal("http://localhost:18081/v1/connect/authorize", root.GetProperty("authorization_endpoint").GetString());
        Assert.Equal("http://localhost:18081/v1/connect/token", root.GetProperty("token_endpoint").GetString());
        Assert.Equal("http://localhost:18081/v1/connect/userinfo", root.GetProperty("userinfo_endpoint").GetString());
        Assert.Equal("http://localhost:18081/v1/connect/revoke", root.GetProperty("revocation_endpoint").GetString());
        Assert.Equal("http://localhost:18081/v1/connect/endsession", root.GetProperty("end_session_endpoint").GetString());

        var codeChallengeMethods = ReadStringArray(root, "code_challenge_methods_supported");
        Assert.Equal(["S256"], codeChallengeMethods);

        var grantTypes = ReadStringArray(root, "grant_types_supported");
        Assert.Contains("authorization_code", grantTypes, StringComparer.Ordinal);
        Assert.Contains("refresh_token", grantTypes, StringComparer.Ordinal);

        var responseTypes = ReadStringArray(root, "response_types_supported");
        Assert.Equal(["code"], responseTypes);

        var responseModes = ReadStringArray(root, "response_modes_supported");
        Assert.Contains("query", responseModes, StringComparer.Ordinal);

        var scopes = ReadStringArray(root, "scopes_supported");
        Assert.Contains("openid", scopes, StringComparer.Ordinal);
        Assert.Contains("profile", scopes, StringComparer.Ordinal);
        Assert.Contains("offline_access", scopes, StringComparer.Ordinal);
        Assert.Contains("api", scopes, StringComparer.Ordinal);

        var signingAlgs = ReadStringArray(root, "id_token_signing_alg_values_supported");
        Assert.Contains("RS256", signingAlgs, StringComparer.Ordinal);

        var tokenAuthMethods = ReadStringArray(root, "token_endpoint_auth_methods_supported");
        Assert.Contains("client_secret_basic", tokenAuthMethods, StringComparer.Ordinal);

        using var jwksResponse = await client.GetAsync("/v1/.well-known/jwks", token);
        Assert.Equal(HttpStatusCode.OK, jwksResponse.StatusCode);
        using var jwks = JsonDocument.Parse(await jwksResponse.Content.ReadAsStringAsync(token));
        var keys = jwks.RootElement.GetProperty("keys");
        Assert.True(keys.GetArrayLength() >= 1);
    }

    private static string[] ReadStringArray(JsonElement root, string propertyName) =>
        root.GetProperty(propertyName)
            .EnumerateArray()
            .Select(static element => element.GetString() ?? string.Empty)
            .ToArray();
}
