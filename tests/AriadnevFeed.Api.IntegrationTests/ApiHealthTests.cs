using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using AriadnevFeed.Tests.Support;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace AriadnevFeed.Api.IntegrationTests;

public sealed class ApiHealthTests(PlatformContainers platform) : IClassFixture<PlatformContainers>
{
    [Fact]
    public async Task ServesHealthyRootAndNegotiatesBothRepresentations()
    {
        var token = TestContext.Current.CancellationToken;
        await using var factory = new WebApplicationFactory<ApiHost>().WithWebHostBuilder(host =>
            host.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(platform.ConnectionSettings)));
        using var client = factory.CreateClient();

        using var health = await client.GetAsync("/v1/health", token);
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        Assert.Equal("Healthy", await health.Content.ReadAsStringAsync(token));

        foreach (var mediaType in new[] { "application/prs.hal-forms+json", "application/hal+json" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/v1");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(mediaType));
            using var response = await client.SendAsync(request, token);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(mediaType, response.Content.Headers.ContentType?.MediaType);
            using var resource = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            Assert.Equal("/v1", resource.RootElement.GetProperty("_links").GetProperty("self").GetProperty("href").GetString());
        }

        using var unacceptable = new HttpRequestMessage(HttpMethod.Get, "/v1");
        unacceptable.Headers.Accept.ParseAdd("application/xml");
        using var problem = await client.SendAsync(unacceptable, token);
        Assert.Equal(HttpStatusCode.NotAcceptable, problem.StatusCode);
        Assert.Equal("application/problem+json", problem.Content.Headers.ContentType?.MediaType);
    }
}
