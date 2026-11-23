using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using AriadnevFeed.Tests.Support;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace AriadnevFeed.Api.ContractTests;

public sealed class OpenApiContractTests
{
    [Fact]
    public async Task GeneratedContractMatchesTheCheckedInOpenApiDocument()
    {
        var token = TestContext.Current.CancellationToken;
        var root = RepositoryRoot.Find();
        var generated = await File.ReadAllBytesAsync(Path.Combine(root, "src", "AriadnevFeed.Api", "obj", "openapi", "v1.json"), token);
        var committed = await File.ReadAllBytesAsync(Path.Combine(root, "api", "openapi", "v1.json"), token);

        Assert.Equal(committed, generated);
        using var document = JsonDocument.Parse(committed);
        Assert.StartsWith("3.1.", document.RootElement.GetProperty("openapi").GetString(), StringComparison.Ordinal);
        var content = document.RootElement.GetProperty("paths").GetProperty("/v1").GetProperty("get")
            .GetProperty("responses").GetProperty("200").GetProperty("content");
        Assert.True(content.TryGetProperty("application/prs.hal-forms+json", out _));
        Assert.True(content.TryGetProperty("application/hal+json", out _));
    }

    [Fact]
    public async Task RootResponseHasSelfLink()
    {
        var token = TestContext.Current.CancellationToken;
        await using var factory = new WebApplicationFactory<ApiHost>();
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/prs.hal-forms+json"));
        using var response = await client.SendAsync(request, token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        Assert.Equal("/v1", document.RootElement.GetProperty("_links").GetProperty("self").GetProperty("href").GetString());
    }

    [Fact]
    public async Task ContractIsCompatibleWithTheSeed()
    {
        var start = new ProcessStartInfo
        {
            FileName = "oasdiff",
            UseShellExecute = false,
            WorkingDirectory = RepositoryRoot.Find(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "breaking", ".policy/contracts/openapi-seed-v1.json", "api/openapi/v1.json", "--fail-on", "ERR" },
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start oasdiff.");
        var token = TestContext.Current.CancellationToken;
        var stdout = process.StandardOutput.ReadToEndAsync(token);
        var stderr = process.StandardError.ReadToEndAsync(token);
        await process.WaitForExitAsync(token);

        Assert.True(process.ExitCode == 0, await stdout + await stderr);
    }
}
