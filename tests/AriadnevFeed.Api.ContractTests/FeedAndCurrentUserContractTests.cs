using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using AriadnevFeed.Api.Feed;
using AriadnevFeed.Api.Hypermedia;
using AriadnevFeed.Api.Identity;
using AriadnevFeed.Tests.Support;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace AriadnevFeed.Api.ContractTests;

public sealed class FeedAndCurrentUserContractTests
{
    [Fact]
    public async Task OpenApiDeclaresOperationsMediaTypesSchemasAndOidcSecurity()
    {
        var token = TestContext.Current.CancellationToken;
        var root = RepositoryRoot.Find();
        var committed = await File.ReadAllBytesAsync(Path.Combine(root, "api", "openapi", "v1.json"), token);
        using var document = JsonDocument.Parse(committed);
        var paths = document.RootElement.GetProperty("paths");

        AssertOperation(paths, "/v1", "getRoot", "#/components/schemas/RootResource", ["400", "406", "500"], expectOidc: false);
        AssertOperation(paths, "/v1/feed/items", "listFeedItems", "#/components/schemas/FeedItemCollection", ["400", "406", "500"], expectOidc: false);
        AssertOperation(paths, "/v1/feed/items/{id}", "getFeedItem", "#/components/schemas/FeedItem", ["400", "404", "406", "500"], expectOidc: false);
        AssertOperation(paths, "/v1/me", "getCurrentUser", "#/components/schemas/CurrentUser", ["400", "401", "403", "406", "500"], expectOidc: true);

        AssertListParameters(paths.GetProperty("/v1/feed/items").GetProperty("get").GetProperty("parameters"));

        var components = document.RootElement.GetProperty("components");
        var schemas = components.GetProperty("schemas");
        AssertRequiredSchemas(schemas);

        var securitySchemes = components.GetProperty("securitySchemes");
        var oidc = securitySchemes.GetProperty("oidc");
        Assert.Equal("openIdConnect", oidc.GetProperty("type").GetString());
        Assert.Equal("/v1/.well-known/openid-configuration", oidc.GetProperty("openIdConnectUrl").GetString());
    }

    [Fact]
    public async Task RootResponseAdvertisesExpectedUserIndependentLinks()
    {
        var token = TestContext.Current.CancellationToken;
        await using var factory = new WebApplicationFactory<ApiHost>();
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(HalNegotiation.HalForms));
        using var response = await client.SendAsync(request, token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("public, max-age=60", response.Headers.CacheControl?.ToString());

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        Assert.False(document.RootElement.TryGetProperty("_templates", out _));
        var links = document.RootElement.GetProperty("_links");

        Assert.Equal("/v1", links.GetProperty("self").GetProperty("href").GetString());

        var feedItems = links.GetProperty("feedItems");
        Assert.Equal("/v1/feed/items{?cursor,limit}", feedItems.GetProperty("href").GetString());
        Assert.True(feedItems.GetProperty("templated").GetBoolean());

        Assert.Equal("/v1/me", links.GetProperty("me").GetProperty("href").GetString());

        var oidc = links.GetProperty("openidConfiguration");
        Assert.Equal("/v1/.well-known/openid-configuration", oidc.GetProperty("href").GetString());
        Assert.Equal("application/json", oidc.GetProperty("type").GetString());
    }

    [Fact]
    public async Task CurrentUserSerializesWithExactContractPropertyNamesAndNoTemplates()
    {
        var userId = Guid.CreateVersion7();
        var resource = new CurrentUser(
            userId,
            "Ada Lovelace",
            "ada-lovelace",
            AvatarUrl: null,
            Roles: ["admin"],
            new CurrentUserLinks(new Link("/v1/me")));

        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Headers.Accept = HalNegotiation.HalForms;
        context.Response.Body = new MemoryStream();

        await HalResults.Ok(context, resource, CachePolicy.PrivateNoStore).ExecuteAsync(context);

        context.Response.Body.Position = 0;
        using var doc = JsonDocument.Parse(context.Response.Body);
        var root = doc.RootElement;
        Assert.Equal(userId.ToString("D"), root.GetProperty("id").GetString());
        Assert.Equal("Ada Lovelace", root.GetProperty("displayName").GetString());
        Assert.Equal("ada-lovelace", root.GetProperty("githubLogin").GetString());
        Assert.False(root.TryGetProperty("gitHubLogin", out _));
        Assert.Equal(JsonValueKind.Null, root.GetProperty("avatarUrl").ValueKind);
        Assert.Equal(["admin"], root.GetProperty("roles").EnumerateArray().Select(static role => role.GetString()).ToArray());
        Assert.Equal("/v1/me", root.GetProperty("_links").GetProperty("self").GetProperty("href").GetString());
        Assert.False(root.TryGetProperty("_templates", out _));
    }

    private static void AssertOperation(
        JsonElement paths,
        string path,
        string expectedOperationId,
        string expectedSuccessSchemaRef,
        string[] expectedProblemStatuses,
        bool expectOidc)
    {
        var operation = paths.GetProperty(path).GetProperty("get");
        Assert.Equal(expectedOperationId, operation.GetProperty("operationId").GetString());
        Assert.False(string.IsNullOrWhiteSpace(operation.GetProperty("summary").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(operation.GetProperty("description").GetString()));

        var responses = operation.GetProperty("responses");
        var okContent = responses.GetProperty("200").GetProperty("content");
        Assert.Equal(expectedSuccessSchemaRef, okContent.GetProperty(HalNegotiation.HalForms).GetProperty("schema").GetProperty("$ref").GetString());
        Assert.Equal(expectedSuccessSchemaRef, okContent.GetProperty(HalNegotiation.Hal).GetProperty("schema").GetProperty("$ref").GetString());

        foreach (var status in expectedProblemStatuses)
        {
            var problemSchema = responses.GetProperty(status).GetProperty("content").GetProperty(Problems.MediaType).GetProperty("schema");
            Assert.Equal("#/components/schemas/ProblemDetails", problemSchema.GetProperty("$ref").GetString());
        }

        if (expectOidc)
        {
            var security = operation.GetProperty("security");
            Assert.Equal(1, security.GetArrayLength());
            var scopes = security[0].GetProperty("oidc").EnumerateArray().Select(static s => s.GetString()).ToArray();
            Assert.Equal(["api"], scopes);
        }
        else
        {
            Assert.False(operation.TryGetProperty("security", out _));
        }
    }

    private static void AssertListParameters(JsonElement parameters)
    {
        var byName = parameters.EnumerateArray().ToDictionary(
            static p => p.GetProperty("name").GetString()!,
            StringComparer.Ordinal);

        var cursor = byName["cursor"];
        Assert.Equal("query", cursor.GetProperty("in").GetString());
        Assert.Equal("string", cursor.GetProperty("schema").GetProperty("type").GetString());
        Assert.Equal(200, cursor.GetProperty("schema").GetProperty("maxLength").GetInt32());

        var limit = byName["limit"];
        Assert.Equal("query", limit.GetProperty("in").GetString());
        Assert.Equal("integer", limit.GetProperty("schema").GetProperty("type").GetString());
        Assert.Equal(1, limit.GetProperty("schema").GetProperty("minimum").GetInt32());
        Assert.Equal(50, limit.GetProperty("schema").GetProperty("maximum").GetInt32());
        Assert.Equal(20, limit.GetProperty("schema").GetProperty("default").GetInt32());
    }

    private static void AssertRequiredSchemas(JsonElement schemas)
    {
        Assert.False(schemas.TryGetProperty("Resource", out _));
        Assert.True(schemas.TryGetProperty("RootResource", out _));
        Assert.True(schemas.TryGetProperty("FeedItemCollection", out _));
        Assert.True(schemas.TryGetProperty("FeedItem", out _));
        Assert.True(schemas.TryGetProperty("FeedSource", out _));
        Assert.True(schemas.TryGetProperty("CurrentUser", out _));
        Assert.True(schemas.TryGetProperty("Link", out _));
        Assert.True(schemas.TryGetProperty("ProblemDetails", out _));

        AssertRequiredProperties(schemas.GetProperty("RootResource"), "_links");
        AssertRequiredProperties(schemas.GetProperty("RootLinks"), "self", "feedItems", "me", "openidConfiguration");

        AssertRequiredProperties(schemas.GetProperty("FeedItemCollection"), "pageSize", "_links", "_embedded");
        AssertRequiredProperties(schemas.GetProperty("FeedItemCollectionLinks"), "self");
        var collectionLinksProps = schemas.GetProperty("FeedItemCollectionLinks").GetProperty("properties");
        Assert.Equal("#/components/schemas/Link", collectionLinksProps.GetProperty("next").GetProperty("$ref").GetString());
        var collectionLinksRequired = GetRequiredNames(schemas.GetProperty("FeedItemCollectionLinks"));
        Assert.DoesNotContain("next", collectionLinksRequired, StringComparer.Ordinal);

        AssertRequiredProperties(schemas.GetProperty("FeedItem"), "id", "title", "language", "listedAt", "_links", "_embedded");
        AssertRequiredProperties(schemas.GetProperty("FeedItemLinks"), "self", "original", "collection");
        AssertRequiredProperties(schemas.GetProperty("FeedItemEmbedded"), "source");

        AssertRequiredProperties(schemas.GetProperty("FeedSource"), "id", "name", "siteUrl", "_links");
        var sourceLinks = schemas.GetProperty("FeedSourceLinks");
        AssertRequiredProperties(sourceLinks, "site");
        Assert.False(sourceLinks.GetProperty("properties").TryGetProperty("self", out _));

        AssertRequiredProperties(schemas.GetProperty("CurrentUser"), "id", "displayName", "githubLogin", "roles", "_links");
        AssertRequiredProperties(schemas.GetProperty("CurrentUserLinks"), "self");
    }

    private static void AssertRequiredProperties(JsonElement schema, params string[] expectedRequired)
    {
        var required = GetRequiredNames(schema);
        foreach (var name in expectedRequired)
        {
            Assert.Contains(name, required, StringComparer.Ordinal);
        }
    }

    private static string[] GetRequiredNames(JsonElement schema) =>
        schema.GetProperty("required").EnumerateArray().Select(static item => item.GetString()!).ToArray();
}
