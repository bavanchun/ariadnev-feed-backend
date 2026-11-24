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

        var schemas = document.RootElement.GetProperty("components").GetProperty("schemas");
        var resourceSchema = schemas.GetProperty("RootResource");
        var resourceRequired = resourceSchema.GetProperty("required").EnumerateArray().Select(static item => item.GetString()).ToArray();
        Assert.Contains("_links", resourceRequired, StringComparer.Ordinal);
        Assert.DoesNotContain("_embedded", resourceRequired, StringComparer.Ordinal);
        Assert.DoesNotContain("_templates", resourceRequired, StringComparer.Ordinal);

        var rootLinksSchema = schemas.GetProperty("RootLinks");
        var rootLinksRequired = rootLinksSchema.GetProperty("required").EnumerateArray().Select(static item => item.GetString()).ToArray();
        Assert.Contains("self", rootLinksRequired, StringComparer.Ordinal);
        Assert.Equal("#/components/schemas/Link", rootLinksSchema.GetProperty("properties").GetProperty("self").GetProperty("$ref").GetString());

        var linkSchema = schemas.GetProperty("Link");
        var linkRequired = linkSchema.GetProperty("required").EnumerateArray().Select(static item => item.GetString()).ToArray();
        Assert.Contains("href", linkRequired, StringComparer.Ordinal);
    }

    [Fact]
    public async Task CacheableOperationsDeclareNotModifiedCacheHeadersAndFeedItemLanguageEnum()
    {
        var token = TestContext.Current.CancellationToken;
        var root = RepositoryRoot.Find();
        var committed = await File.ReadAllBytesAsync(Path.Combine(root, "api", "openapi", "v1.json"), token);
        using var document = JsonDocument.Parse(committed);

        var paths = document.RootElement.GetProperty("paths");
        foreach (var path in new[] { "/v1", "/v1/feed/items", "/v1/feed/items/{id}" })
        {
            var responses = paths.GetProperty(path).GetProperty("get").GetProperty("responses");
            AssertCacheHeaders(responses.GetProperty("200"));

            var notModified = responses.GetProperty("304");
            Assert.Equal("Not Modified", notModified.GetProperty("description").GetString());
            Assert.False(notModified.TryGetProperty("content", out _));
            AssertCacheHeaders(notModified);
        }

        var meResponses = paths.GetProperty("/v1/me").GetProperty("get").GetProperty("responses");
        Assert.False(meResponses.TryGetProperty("304", out _));

        var languageSchema = document.RootElement
            .GetProperty("components")
            .GetProperty("schemas")
            .GetProperty("FeedItem")
            .GetProperty("properties")
            .GetProperty("language");
        Assert.Equal("string", languageSchema.GetProperty("type").GetString());
        var allowedLanguages = languageSchema.GetProperty("enum").EnumerateArray().Select(static item => item.GetString()).ToArray();
        Assert.Equal(["vi", "en"], allowedLanguages);
    }

    private static void AssertCacheHeaders(JsonElement response)
    {
        var headers = response.GetProperty("headers");
        foreach (var headerName in new[] { "ETag", "Cache-Control", "Vary" })
        {
            var header = headers.GetProperty(headerName);
            Assert.False(string.IsNullOrWhiteSpace(header.GetProperty("description").GetString()));
            Assert.Equal("string", header.GetProperty("schema").GetProperty("type").GetString());
        }
    }

    [Fact]
    public async Task AllApiOperationsDeclareRateLimitHeadersAndTooManyRequestsResponse()
    {
        var token = TestContext.Current.CancellationToken;
        var root = RepositoryRoot.Find();
        var committed = await File.ReadAllBytesAsync(Path.Combine(root, "api", "openapi", "v1.json"), token);
        using var document = JsonDocument.Parse(committed);

        var paths = document.RootElement.GetProperty("paths");
        foreach (var path in new[] { "/v1", "/v1/feed/items", "/v1/feed/items/{id}", "/v1/me" })
        {
            var responses = paths.GetProperty(path).GetProperty("get").GetProperty("responses");
            AssertRateLimitHeaders(responses.GetProperty("200"));
            if (responses.TryGetProperty("304", out var notModified))
            {
                AssertRateLimitHeaders(notModified);
            }

            var tooManyRequests = responses.GetProperty("429");
            Assert.False(string.IsNullOrWhiteSpace(tooManyRequests.GetProperty("description").GetString()));
            var problemSchema = tooManyRequests.GetProperty("content")
                .GetProperty("application/problem+json")
                .GetProperty("schema")
                .GetProperty("$ref")
                .GetString();
            Assert.Equal("#/components/schemas/ProblemDetails", problemSchema);
            AssertRateLimitHeaders(tooManyRequests);

            var retryAfter = tooManyRequests.GetProperty("headers").GetProperty("Retry-After");
            Assert.False(string.IsNullOrWhiteSpace(retryAfter.GetProperty("description").GetString()));
            Assert.Equal("integer", retryAfter.GetProperty("schema").GetProperty("type").GetString());
        }
    }

    private static void AssertRateLimitHeaders(JsonElement response)
    {
        var headers = response.GetProperty("headers");
        foreach (var headerName in new[] { "RateLimit-Policy", "RateLimit" })
        {
            var header = headers.GetProperty(headerName);
            Assert.False(string.IsNullOrWhiteSpace(header.GetProperty("description").GetString()));
            Assert.Equal("string", header.GetProperty("schema").GetProperty("type").GetString());
        }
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
        await AssertNoBreakingChangesAsync(".policy/contracts/openapi-seed-v1.json", TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ContractIsCompatibleWithThePreviousCommittedContract()
    {
        var token = TestContext.Current.CancellationToken;
        var root = RepositoryRoot.Find();
        var previousContent = await ReadGitFileAsync(root, "origin/develop:api/openapi/v1.json", token)
            ?? await ReadGitFileAsync(root, "HEAD:api/openapi/v1.json", token);
        Assert.NotNull(previousContent);

        var tempFile = Path.Combine(Path.GetTempPath(), $"ariadnev-base-openapi-{Guid.NewGuid():N}.json");
        try
        {
            await File.WriteAllTextAsync(tempFile, previousContent, token);
            await AssertNoBreakingChangesAsync(tempFile, token);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    private static async Task AssertNoBreakingChangesAsync(string baselinePath, CancellationToken token)
    {
        var start = new ProcessStartInfo
        {
            FileName = "oasdiff",
            UseShellExecute = false,
            WorkingDirectory = RepositoryRoot.Find(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "breaking", baselinePath, "api/openapi/v1.json", "--fail-on", "ERR" },
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start oasdiff.");
        var stdout = process.StandardOutput.ReadToEndAsync(token);
        var stderr = process.StandardError.ReadToEndAsync(token);
        await process.WaitForExitAsync(token).ConfigureAwait(false);

        Assert.True(process.ExitCode == 0, await stdout.ConfigureAwait(false) + await stderr.ConfigureAwait(false));
    }

    private static async Task<string?> ReadGitFileAsync(string workingDirectory, string objectSpec, CancellationToken token)
    {
        var start = new ProcessStartInfo
        {
            FileName = "git",
            UseShellExecute = false,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "show", objectSpec },
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start git.");
        var stdout = process.StandardOutput.ReadToEndAsync(token);
        var stderr = process.StandardError.ReadToEndAsync(token);
        await process.WaitForExitAsync(token).ConfigureAwait(false);
        _ = await stderr.ConfigureAwait(false);
        return process.ExitCode == 0 ? await stdout.ConfigureAwait(false) : null;
    }
}
