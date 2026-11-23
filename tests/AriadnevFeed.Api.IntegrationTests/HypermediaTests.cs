using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using AriadnevFeed.Api.Hypermedia;
using AriadnevFeed.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AriadnevFeed.Api.IntegrationTests;

public sealed class HypermediaTests(PlatformContainers platform) : IClassFixture<PlatformContainers>
{
    private const string TemplatedSamplePath = "/v1/hypermedia-sample";

    [Fact]
    public async Task NegotiatesHalFormsAndHalAndSetsVaryAccept()
    {
        var token = TestContext.Current.CancellationToken;
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();

        using var wildcardRequest = new HttpRequestMessage(HttpMethod.Get, "/v1");
        wildcardRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
        using var wildcardResponse = await client.SendAsync(wildcardRequest, token);

        Assert.Equal(HttpStatusCode.OK, wildcardResponse.StatusCode);
        Assert.Equal(HalNegotiation.HalForms, wildcardResponse.Content.Headers.ContentType?.MediaType);
        Assert.Contains("Accept", wildcardResponse.Headers.Vary, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("{\"_links\":{\"self\":{\"href\":\"/v1\"}}}", await wildcardResponse.Content.ReadAsStringAsync(token));

        using var halFormsRequest = new HttpRequestMessage(HttpMethod.Get, TemplatedSamplePath);
        halFormsRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(HalNegotiation.HalForms));
        using var halFormsResponse = await client.SendAsync(halFormsRequest, token);

        Assert.Equal(HttpStatusCode.OK, halFormsResponse.StatusCode);
        Assert.Equal(HalNegotiation.HalForms, halFormsResponse.Content.Headers.ContentType?.MediaType);
        Assert.Contains("Accept", halFormsResponse.Headers.Vary, StringComparer.OrdinalIgnoreCase);
        using var halFormsBody = JsonDocument.Parse(await halFormsResponse.Content.ReadAsStringAsync(token));
        Assert.True(halFormsBody.RootElement.TryGetProperty("_templates", out _));

        using var halRequest = new HttpRequestMessage(HttpMethod.Get, TemplatedSamplePath);
        halRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(HalNegotiation.Hal));
        using var halResponse = await client.SendAsync(halRequest, token);

        Assert.Equal(HttpStatusCode.OK, halResponse.StatusCode);
        Assert.Equal(HalNegotiation.Hal, halResponse.Content.Headers.ContentType?.MediaType);
        Assert.Contains("Accept", halResponse.Headers.Vary, StringComparer.OrdinalIgnoreCase);
        using var halBody = JsonDocument.Parse(await halResponse.Content.ReadAsStringAsync(token));
        Assert.False(halBody.RootElement.TryGetProperty("_templates", out _));
        Assert.Equal(TemplatedSamplePath, halBody.RootElement.GetProperty("_links").GetProperty("self").GetProperty("href").GetString());

        using var jsonRequest = new HttpRequestMessage(HttpMethod.Get, TemplatedSamplePath);
        jsonRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var jsonResponse = await client.SendAsync(jsonRequest, token);

        Assert.Equal(HttpStatusCode.OK, jsonResponse.StatusCode);
        Assert.Equal(HalNegotiation.HalForms, jsonResponse.Content.Headers.ContentType?.MediaType);
        Assert.Contains("Accept", jsonResponse.Headers.Vary, StringComparer.OrdinalIgnoreCase);
        using var jsonBody = JsonDocument.Parse(await jsonResponse.Content.ReadAsStringAsync(token));
        Assert.True(jsonBody.RootElement.TryGetProperty("_templates", out _));
    }

    [Fact]
    public async Task RejectsUnacceptableAndMalformedAcceptHeadersWithProblemDetails()
    {
        var token = TestContext.Current.CancellationToken;
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();

        using var unacceptableRequest = new HttpRequestMessage(HttpMethod.Get, "/v1");
        unacceptableRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html"));
        using var unacceptableResponse = await client.SendAsync(unacceptableRequest, token);

        Assert.Equal(HttpStatusCode.NotAcceptable, unacceptableResponse.StatusCode);
        Assert.Equal(Problems.MediaType, unacceptableResponse.Content.Headers.ContentType?.MediaType);
        Assert.Contains("Accept", unacceptableResponse.Headers.Vary, StringComparer.OrdinalIgnoreCase);
        using var unacceptableProblem = JsonDocument.Parse(await unacceptableResponse.Content.ReadAsStringAsync(token));
        Assert.Equal(Problems.DefaultType, unacceptableProblem.RootElement.GetProperty("type").GetString());
        Assert.Equal(StatusCodes.Status406NotAcceptable, unacceptableProblem.RootElement.GetProperty("status").GetInt32());

        using var malformedRequest = new HttpRequestMessage(HttpMethod.Get, "/v1");
        Assert.True(malformedRequest.Headers.TryAddWithoutValidation("Accept", "not-a-media-type"));
        using var malformedResponse = await client.SendAsync(malformedRequest, token);

        Assert.Equal(HttpStatusCode.BadRequest, malformedResponse.StatusCode);
        Assert.Equal(Problems.MediaType, malformedResponse.Content.Headers.ContentType?.MediaType);
        Assert.Contains("Accept", malformedResponse.Headers.Vary, StringComparer.OrdinalIgnoreCase);
        using var malformedProblem = JsonDocument.Parse(await malformedResponse.Content.ReadAsStringAsync(token));
        Assert.Equal(Problems.DefaultType, malformedProblem.RootElement.GetProperty("type").GetString());
        Assert.Equal(StatusCodes.Status400BadRequest, malformedProblem.RootElement.GetProperty("status").GetInt32());
    }

    [Fact]
    public async Task HonoursIfNoneMatchWithNotModified()
    {
        var token = TestContext.Current.CancellationToken;
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();

        using var initialRequest = new HttpRequestMessage(HttpMethod.Get, "/v1");
        initialRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(HalNegotiation.HalForms));
        using var initialResponse = await client.SendAsync(initialRequest, token);

        Assert.Equal(HttpStatusCode.OK, initialResponse.StatusCode);
        var etag = initialResponse.Headers.ETag;
        Assert.NotNull(etag);
        Assert.False(etag.IsWeak);

        using var conditionalRequest = new HttpRequestMessage(HttpMethod.Get, "/v1");
        conditionalRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(HalNegotiation.HalForms));
        conditionalRequest.Headers.IfNoneMatch.Add(etag);
        using var conditionalResponse = await client.SendAsync(conditionalRequest, token);

        Assert.Equal(HttpStatusCode.NotModified, conditionalResponse.StatusCode);
        Assert.Empty(await conditionalResponse.Content.ReadAsByteArrayAsync(token));
        Assert.Equal(etag, conditionalResponse.Headers.ETag);
        Assert.Contains("Accept", conditionalResponse.Headers.Vary, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task IdenticalRootBodiesHaveDistinctStrongETagsAcrossNegotiatedRepresentations()
    {
        var token = TestContext.Current.CancellationToken;
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();

        using var formsRequest = new HttpRequestMessage(HttpMethod.Get, "/v1");
        formsRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(HalNegotiation.HalForms));
        using var formsResponse = await client.SendAsync(formsRequest, token);
        var formsBody = await formsResponse.Content.ReadAsStringAsync(token);
        var formsETag = formsResponse.Headers.ETag;

        using var halRequest = new HttpRequestMessage(HttpMethod.Get, "/v1");
        halRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(HalNegotiation.Hal));
        using var halResponse = await client.SendAsync(halRequest, token);
        var halBody = await halResponse.Content.ReadAsStringAsync(token);
        var halETag = halResponse.Headers.ETag;

        Assert.Equal(HttpStatusCode.OK, formsResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, halResponse.StatusCode);
        Assert.Equal(formsBody, halBody);
        Assert.NotNull(formsETag);
        Assert.NotNull(halETag);
        Assert.False(formsETag.IsWeak);
        Assert.False(halETag.IsWeak);
        Assert.NotEqual(formsETag, halETag);

        using var crossVariantRequest = new HttpRequestMessage(HttpMethod.Get, "/v1");
        crossVariantRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(HalNegotiation.Hal));
        crossVariantRequest.Headers.IfNoneMatch.Add(formsETag);
        using var crossVariantResponse = await client.SendAsync(crossVariantRequest, token);

        Assert.Equal(HttpStatusCode.OK, crossVariantResponse.StatusCode);
        Assert.Equal(HalNegotiation.Hal, crossVariantResponse.Content.Headers.ContentType?.MediaType);
        Assert.Equal(halETag, crossVariantResponse.Headers.ETag);

        using var matchingHalRequest = new HttpRequestMessage(HttpMethod.Get, "/v1");
        matchingHalRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(HalNegotiation.Hal));
        matchingHalRequest.Headers.IfNoneMatch.Add(halETag);
        using var matchingHalResponse = await client.SendAsync(matchingHalRequest, token);

        Assert.Equal(HttpStatusCode.NotModified, matchingHalResponse.StatusCode);
        Assert.Empty(await matchingHalResponse.Content.ReadAsByteArrayAsync(token));
        Assert.Equal(halETag, matchingHalResponse.Headers.ETag);
    }

    private WebApplicationFactory<ApiHost> CreateFactory() =>
        new WebApplicationFactory<ApiHost>().WithWebHostBuilder(host =>
        {
            host.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(platform.ConnectionSettings));
            host.ConfigureServices(services => services.AddSingleton<IStartupFilter, SampleTemplatedResourceFilter>());
        });

    private sealed class SampleTemplatedResourceFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) =>
            app =>
            {
                app.Use(async (context, nextMiddleware) =>
                {
                    if (string.Equals(context.Request.Path.Value, TemplatedSamplePath, StringComparison.Ordinal))
                    {
                        var resource = new Resource(
                            new RootLinks(new Link(TemplatedSamplePath)),
                            Templates: new Dictionary<string, Template>(StringComparer.Ordinal)
                            {
                                ["default"] = new("POST", TemplatedSamplePath, [new TemplateProperty("title", Required: true)]),
                            });
                        await HalResults.Ok(context, resource, CachePolicy.Public(TimeSpan.FromSeconds(60))).ExecuteAsync(context).ConfigureAwait(false);
                        return;
                    }

                    await nextMiddleware().ConfigureAwait(false);
                });

                next(app);
            };
    }
}
