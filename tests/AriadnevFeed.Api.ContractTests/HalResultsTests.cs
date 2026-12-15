using System.Text.Json;
using System.Text.Json.Serialization;
using AriadnevFeed.Api.Hypermedia;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Net.Http.Headers;
using Xunit;

namespace AriadnevFeed.Api.ContractTests;

public sealed class HalResultsTests
{
    [Fact]
    public async Task SerializesTypedResourcesAndOmitsTemplatesOnlyInHal()
    {
        var resource = CreateSampleResource();

        var formsContext = CreateHttpContext(HalNegotiation.HalForms);
        var formsResult = HalResults.Ok(formsContext, resource, CachePolicy.Public(TimeSpan.FromSeconds(60)));
        await formsResult.ExecuteAsync(formsContext);

        Assert.Equal(StatusCodes.Status200OK, formsContext.Response.StatusCode);
        Assert.Equal(HalNegotiation.HalForms, formsContext.Response.ContentType);

        using var formsDoc = ParseBody(formsContext);
        Assert.Equal("Example", formsDoc.RootElement.GetProperty("title").GetString());
        Assert.Equal(JsonValueKind.Null, formsDoc.RootElement.GetProperty("summary").ValueKind);
        Assert.False(formsDoc.RootElement.TryGetProperty("optionalNote", out _));
        Assert.Equal("/v1/sample", formsDoc.RootElement.GetProperty("_links").GetProperty("self").GetProperty("href").GetString());
        Assert.True(formsDoc.RootElement.TryGetProperty("_templates", out var topTemplates));
        Assert.Equal("POST", topTemplates.GetProperty("default").GetProperty("method").GetString());
        var embeddedFormsItem = formsDoc.RootElement.GetProperty("_embedded").GetProperty("child");
        Assert.True(embeddedFormsItem.TryGetProperty("_templates", out _));

        var halContext = CreateHttpContext(HalNegotiation.Hal);
        var halResult = HalResults.Ok(halContext, resource, CachePolicy.Public(TimeSpan.FromSeconds(60)));
        await halResult.ExecuteAsync(halContext);

        Assert.Equal(StatusCodes.Status200OK, halContext.Response.StatusCode);
        Assert.Equal(HalNegotiation.Hal, halContext.Response.ContentType);

        using var halDoc = ParseBody(halContext);
        Assert.Equal("Example", halDoc.RootElement.GetProperty("title").GetString());
        Assert.False(halDoc.RootElement.TryGetProperty("_templates", out _));
        var embeddedHalItem = halDoc.RootElement.GetProperty("_embedded").GetProperty("child");
        Assert.Equal("Nested", embeddedHalItem.GetProperty("title").GetString());
        Assert.False(embeddedHalItem.TryGetProperty("_templates", out _));

        Assert.NotEqual(formsContext.Response.Headers.ETag.ToString(), halContext.Response.Headers.ETag.ToString(), StringComparer.Ordinal);
    }

    [Fact]
    public async Task IdenticalBodiesAcrossRepresentationsProduceDistinctStrongETagsAndDoNotCrossMatch()
    {
        var resource = new RootResource(new RootLinks(
            Self: new Link("/v1"),
            FeedItems: new Link("/v1/feed/items{?cursor,limit}", Templated: true),
            Me: new Link("/v1/me"),
            OpenIdConfiguration: new Link("/v1/.well-known/openid-configuration", Type: "application/json"),
            Rankings: new Link("/v1/rankings/{period}{?cursor,limit}", Templated: true),
            Repositories: new Link("/v1/repositories/{owner}/{name}", Templated: true),
            LiveUpdates: new Link("/v1/rankings/events", Type: "text/event-stream")));

        var formsContext = CreateHttpContext(HalNegotiation.HalForms);
        await HalResults.Ok(formsContext, resource, CachePolicy.Public(TimeSpan.FromSeconds(60))).ExecuteAsync(formsContext);

        var halContext = CreateHttpContext(HalNegotiation.Hal);
        await HalResults.Ok(halContext, resource, CachePolicy.Public(TimeSpan.FromSeconds(60))).ExecuteAsync(halContext);

        var formsBody = ReadBodyString(formsContext);
        var halBody = ReadBodyString(halContext);
        var formsETag = formsContext.Response.Headers.ETag.ToString();
        var halETag = halContext.Response.Headers.ETag.ToString();

        Assert.Equal(formsBody, halBody);
        Assert.StartsWith("\"", formsETag, StringComparison.Ordinal);
        Assert.EndsWith("\"", formsETag, StringComparison.Ordinal);
        Assert.StartsWith("\"", halETag, StringComparison.Ordinal);
        Assert.EndsWith("\"", halETag, StringComparison.Ordinal);
        Assert.NotEqual(formsETag, halETag, StringComparer.Ordinal);

        var crossHalContext = CreateHttpContext(HalNegotiation.Hal);
        crossHalContext.Request.Headers.IfNoneMatch = formsETag;
        await HalResults.Ok(crossHalContext, resource, CachePolicy.Public(TimeSpan.FromSeconds(60))).ExecuteAsync(crossHalContext);
        Assert.Equal(StatusCodes.Status200OK, crossHalContext.Response.StatusCode);
        Assert.Equal(halETag, crossHalContext.Response.Headers.ETag.ToString());
        Assert.True(crossHalContext.Response.Body.Length > 0);

        var crossFormsContext = CreateHttpContext(HalNegotiation.HalForms);
        crossFormsContext.Request.Headers.IfNoneMatch = halETag;
        await HalResults.Ok(crossFormsContext, resource, CachePolicy.Public(TimeSpan.FromSeconds(60))).ExecuteAsync(crossFormsContext);
        Assert.Equal(StatusCodes.Status200OK, crossFormsContext.Response.StatusCode);
        Assert.Equal(formsETag, crossFormsContext.Response.Headers.ETag.ToString());
        Assert.True(crossFormsContext.Response.Body.Length > 0);

        var matchingHalContext = CreateHttpContext(HalNegotiation.Hal);
        matchingHalContext.Request.Headers.IfNoneMatch = halETag;
        await HalResults.Ok(matchingHalContext, resource, CachePolicy.Public(TimeSpan.FromSeconds(60))).ExecuteAsync(matchingHalContext);
        Assert.Equal(StatusCodes.Status304NotModified, matchingHalContext.Response.StatusCode);
        Assert.Equal(0, matchingHalContext.Response.Body.Length);
        Assert.Equal(halETag, matchingHalContext.Response.Headers.ETag.ToString());

        var matchingFormsContext = CreateHttpContext(HalNegotiation.HalForms);
        matchingFormsContext.Request.Headers.IfNoneMatch = formsETag;
        await HalResults.Ok(matchingFormsContext, resource, CachePolicy.Public(TimeSpan.FromSeconds(60))).ExecuteAsync(matchingFormsContext);
        Assert.Equal(StatusCodes.Status304NotModified, matchingFormsContext.Response.StatusCode);
        Assert.Equal(0, matchingFormsContext.Response.Body.Length);
        Assert.Equal(formsETag, matchingFormsContext.Response.Headers.ETag.ToString());
    }

    [Fact]
    public async Task AcceptApplicationJsonReturnsHalFormsRepresentation()
    {
        var resource = CreateSampleResource();
        var context = CreateHttpContext("application/json");

        await HalResults.Ok(context, resource, CachePolicy.Public(TimeSpan.FromSeconds(60))).ExecuteAsync(context);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal(HalNegotiation.HalForms, context.Response.ContentType);
        Assert.Equal(HeaderNames.Accept, context.Response.Headers.Vary.ToString());
        using var document = ParseBody(context);
        Assert.True(document.RootElement.TryGetProperty("_templates", out _));
    }

    [Fact]
    public async Task ETagIsStrongQuotedAndStableForEqualBodies()
    {
        var first = CreateSampleResource();
        var second = CreateSampleResource();

        var firstContext = CreateHttpContext(HalNegotiation.HalForms);
        await HalResults.Ok(firstContext, first, CachePolicy.Public(TimeSpan.FromSeconds(60))).ExecuteAsync(firstContext);

        var secondContext = CreateHttpContext(HalNegotiation.HalForms);
        await HalResults.Ok(secondContext, second, CachePolicy.Public(TimeSpan.FromSeconds(60))).ExecuteAsync(secondContext);

        var firstETag = firstContext.Response.Headers.ETag.ToString();
        var secondETag = secondContext.Response.Headers.ETag.ToString();

        Assert.StartsWith("\"", firstETag, StringComparison.Ordinal);
        Assert.EndsWith("\"", firstETag, StringComparison.Ordinal);
        Assert.False(firstETag.StartsWith("W/", StringComparison.Ordinal));
        Assert.Equal(firstETag, secondETag);
        Assert.Equal("public, max-age=60", firstContext.Response.Headers.CacheControl.ToString());
        Assert.Equal(HeaderNames.Accept, firstContext.Response.Headers.Vary.ToString());
    }

    [Fact]
    public async Task IfNoneMatchReturnsNotModifiedForExactWeakListAndWildcard()
    {
        var resource = CreateSampleResource();

        var initialContext = CreateHttpContext(HalNegotiation.HalForms);
        await HalResults.Ok(initialContext, resource, CachePolicy.Public(TimeSpan.FromSeconds(60))).ExecuteAsync(initialContext);
        var etag = initialContext.Response.Headers.ETag.ToString();

        string[] matchingHeaders =
        [
            etag,
            $"W/{etag}",
            $"\"other\", {etag}, \"another\"",
            $"\"other\", W/{etag}",
            "*",
        ];

        foreach (var header in matchingHeaders)
        {
            var context = CreateHttpContext(HalNegotiation.HalForms);
            context.Request.Headers.IfNoneMatch = header;

            await HalResults.Ok(context, resource, CachePolicy.Public(TimeSpan.FromSeconds(60))).ExecuteAsync(context);

            Assert.Equal(StatusCodes.Status304NotModified, context.Response.StatusCode);
            Assert.Equal(0, context.Response.Body.Length);
            Assert.Equal(etag, context.Response.Headers.ETag.ToString());
            Assert.Equal("public, max-age=60", context.Response.Headers.CacheControl.ToString());
            Assert.Equal(HeaderNames.Accept, context.Response.Headers.Vary.ToString());
        }

        var nonMatchingContext = CreateHttpContext(HalNegotiation.HalForms);
        nonMatchingContext.Request.Headers.IfNoneMatch = "\"different\"";
        await HalResults.Ok(nonMatchingContext, resource, CachePolicy.Public(TimeSpan.FromSeconds(60))).ExecuteAsync(nonMatchingContext);
        Assert.Equal(StatusCodes.Status200OK, nonMatchingContext.Response.StatusCode);
        Assert.True(nonMatchingContext.Response.Body.Length > 0);
    }

    [Fact]
    public async Task PrivateNoStoreOmitsETagAndIgnoresIfNoneMatch()
    {
        var resource = CreateSampleResource();
        var context = CreateHttpContext(HalNegotiation.HalForms);
        context.Request.Headers.IfNoneMatch = "*";

        await HalResults.Ok(context, resource, CachePolicy.PrivateNoStore).ExecuteAsync(context);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal("private, no-store", context.Response.Headers.CacheControl.ToString());
        Assert.True(string.IsNullOrEmpty(context.Response.Headers.ETag));
        Assert.True(context.Response.Body.Length > 0);
    }

    [Theory]
    [InlineData(null, HalNegotiation.HalForms, true)]
    [InlineData("*/*", HalNegotiation.HalForms, true)]
    [InlineData("application/json", HalNegotiation.HalForms, true)]
    [InlineData("application/hal+json;q=0.8, application/prs.hal-forms+json;q=0.8", HalNegotiation.HalForms, true)]
    [InlineData("application/hal+json;q=0.9, application/prs.hal-forms+json;q=0.5", HalNegotiation.Hal, false)]
    [InlineData("application/prs.hal-forms+json;q=0, */*;q=0.5", HalNegotiation.Hal, false)]
    public void NegotiationHonoursQualityAndPrefersHalFormsOnTies(string? accept, string expectedMediaType, bool expectedTemplates)
    {
        var context = CreateHttpContext(accept);

        var ok = HalNegotiation.TryNegotiate(context, out var representation, out var error);

        Assert.True(ok);
        Assert.Null(error);
        Assert.Equal(expectedMediaType, representation.MediaType);
        Assert.Equal(expectedTemplates, representation.IncludeTemplates);
        Assert.Contains(HeaderNames.Accept, context.Response.Headers.Vary.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void NegotiationPreservesExistingVaryHeaderValues()
    {
        var context = CreateHttpContext(HalNegotiation.HalForms);
        context.Response.Headers.Vary = HeaderNames.Authorization;

        Assert.True(HalNegotiation.TryNegotiate(context, out _, out _));

        var vary = string.Join(", ", context.Response.Headers.Vary.ToArray());
        Assert.Contains(HeaderNames.Authorization, vary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(HeaderNames.Accept, vary, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("not-a-media-type")]
    [InlineData("application/hal+json; q=invalid")]
    [InlineData("application/hal+json; q=2.0")]
    [InlineData("application/hal+json; q=0.5; q=0.8")]
    [InlineData("application/hal+json, not-a-media-type")]
    [InlineData("application/hal+json; title=\"unclosed")]
    public void NegotiationReturnsBadRequestProblemForMalformedAccept(string malformedAccept)
    {
        var malformedContext = CreateHttpContext(malformedAccept);
        Assert.False(HalNegotiation.TryNegotiate(malformedContext, out _, out var badRequest));
        var badRequestProblem = Assert.IsType<ProblemHttpResult>(badRequest);
        Assert.Equal(StatusCodes.Status400BadRequest, badRequestProblem.StatusCode);
        Assert.Equal(Problems.DefaultType, badRequestProblem.ProblemDetails.Type);
    }

    [Fact]
    public void NegotiationReturnsNotAcceptableProblemForUnsupportedAccept()
    {
        var unacceptableContext = CreateHttpContext("text/html");
        Assert.False(HalNegotiation.TryNegotiate(unacceptableContext, out _, out var notAcceptable));
        var notAcceptableProblem = Assert.IsType<ProblemHttpResult>(notAcceptable);
        Assert.Equal(StatusCodes.Status406NotAcceptable, notAcceptableProblem.StatusCode);
        Assert.Equal(Problems.DefaultType, notAcceptableProblem.ProblemDetails.Type);
    }

    [Fact]
    public void ProblemsHelpersProduceUniformProblemDetails()
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["limit"] = ["Limit must be between 1 and 50."],
        };
        var badRequest = Problems.BadRequest("Invalid limit", "The limit parameter is out of range.", errors);
        Assert.Equal(StatusCodes.Status400BadRequest, badRequest.StatusCode);
        Assert.Equal(Problems.DefaultType, badRequest.ProblemDetails.Type);
        Assert.Equal("Invalid limit", badRequest.ProblemDetails.Title);
        Assert.Equal("The limit parameter is out of range.", badRequest.ProblemDetails.Detail);
        Assert.True(badRequest.ProblemDetails.Extensions.ContainsKey("errors"));

        var notFound = Problems.NotFound("Feed item not found", "No feed item matched the identifier.");
        Assert.Equal(StatusCodes.Status404NotFound, notFound.StatusCode);
        Assert.Equal(Problems.DefaultType, notFound.ProblemDetails.Type);

        var notAcceptable = Problems.NotAcceptable();
        Assert.Equal(StatusCodes.Status406NotAcceptable, notAcceptable.StatusCode);
        Assert.Equal(Problems.DefaultType, notAcceptable.ProblemDetails.Type);
    }

    [Fact]
    public void ResourceConverterRoundTripsConcreteResource()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            Converters = { new ResourceConverter(includeTemplates: true) },
        };
        var original = new RootResource(
            new RootLinks(
                new Link("/v1"),
                new Link("/v1/feed/items{?cursor,limit}", Templated: true),
                new Link("/v1/me"),
                new Link("/v1/.well-known/openid-configuration", Type: "application/json"),
                new Link("/v1/rankings/{period}{?cursor,limit}", Templated: true),
                new Link("/v1/repositories/{owner}/{name}", Templated: true),
                new Link("/v1/rankings/events", Type: "text/event-stream")),
            Templates: new Dictionary<string, Template>(StringComparer.Ordinal)
            {
                ["default"] = new("POST", "/v1/items", [new TemplateProperty("title", Required: true)]),
            });

        var json = JsonSerializer.Serialize(original, options);
        var deserialized = JsonSerializer.Deserialize<RootResource>(json, options);

        Assert.NotNull(deserialized);
        Assert.Equal("/v1", deserialized.Links.Self.Href);
        Assert.NotNull(deserialized.Templates);
        Assert.Equal("POST", deserialized.Templates["default"].Method);
    }

    private static DefaultHttpContext CreateHttpContext(string? accept)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        if (accept is not null)
        {
            context.Request.Headers.Accept = accept;
        }

        context.Response.Body = new MemoryStream();
        return context;
    }

    private static JsonDocument ParseBody(HttpContext context)
    {
        context.Response.Body.Position = 0;
        return JsonDocument.Parse(context.Response.Body);
    }

    private static string ReadBodyString(HttpContext context)
    {
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body, leaveOpen: true);
        return reader.ReadToEnd();
    }

    private static SampleResource CreateSampleResource()
    {
        var templates = new Dictionary<string, Template>(StringComparer.Ordinal)
        {
            ["default"] = new("POST", "/v1/sample", [new TemplateProperty("title", Required: true)]),
        };
        var child = new SampleChildResource(
            "Nested",
            new SampleLinks(new Link("/v1/sample/child")),
            Templates: templates);

        return new SampleResource(
            "Example",
            Summary: null,
            OptionalNote: null,
            new SampleLinks(new Link("/v1/sample")),
            new SampleEmbedded(child),
            templates);
    }

    private sealed record SampleLinks([property: JsonRequired] Link Self);

    private sealed record SampleEmbedded(SampleChildResource Child);

    private sealed record SampleChildResource(
        string Title,
        [property: JsonPropertyName("_links"), JsonRequired] SampleLinks Links,
        [property: JsonPropertyName("_templates"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyDictionary<string, Template>? Templates = null) : IHalResource
    {
        object IHalResource.Links => Links;
    }

    private sealed record SampleResource(
        string Title,
        string? Summary,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OptionalNote,
        [property: JsonPropertyName("_links"), JsonRequired] SampleLinks Links,
        [property: JsonPropertyName("_embedded"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        SampleEmbedded? Embedded = null,
        [property: JsonPropertyName("_templates"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyDictionary<string, Template>? Templates = null) : IHalResource
    {
        object IHalResource.Links => Links;

        object? IHalResource.Embedded => Embedded;
    }
}
