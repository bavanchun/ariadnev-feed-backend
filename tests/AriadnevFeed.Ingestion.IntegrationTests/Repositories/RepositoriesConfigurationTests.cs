using AriadnevFeed.Infrastructure.Repositories;
using AriadnevFeed.Ingestion.IntegrationTests.Feed;
using AriadnevFeed.Tests.Support;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace AriadnevFeed.Ingestion.IntegrationTests.Repositories;

public sealed class RepositoriesConfigurationTests(PlatformContainers platform) : IClassFixture<PlatformContainers>
{
    private const string DevelopmentValue = "development-value";

    [Theory]
    [InlineData("Production")]
    [InlineData("Development")]
    public async Task StartupFailsWhenCollectionIsEnabledWithoutAToken(string environment)
    {
        var failure = await StartupFailureAsync(environment, ("Repositories:Collection:Enabled", "true"));

        Assert.Contains("Repositories:GitHub:Token is required", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://github.example.com/")]
    [InlineData("http://api.github.com/")]
    [InlineData("https://api.github.com.example.com/")]
    public async Task StartupFailsWhenTheApiHostIsNotGitHubOutsideDevelopment(string apiBaseUrl)
    {
        var failure = await StartupFailureAsync("Production", ("Repositories:GitHub:ApiBaseUrl", apiBaseUrl));

        Assert.Contains("Repositories:GitHub:ApiBaseUrl must be 'https://api.github.com/'", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StartupFailsWhenPrivateAddressesAreAllowedOutsideDevelopment()
    {
        var failure = await StartupFailureAsync("Production", ("Repositories:GitHub:AllowPrivateAddresses", "true"));

        Assert.Contains("Repositories:GitHub:AllowPrivateAddresses", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Repositories:GitHub:Token", "two words", "visible ASCII")]
    [InlineData("Repositories:GitHub:PointReserve", "5000", "PointReserve")]
    [InlineData("Repositories:GitHub:MaxResponseBytes", "5242881", "MaxResponseBytes")]
    [InlineData("Repositories:ExcludedRepositories:0", "not-a-full-name", "ExcludedRepositories")]
    public async Task StartupFailsOnAnUnusableSetting(string key, string value, string expected)
    {
        var failure = await StartupFailureAsync("Development", (key, value));

        Assert.Contains(expected, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CollectionIsOffByDefaultAndNeedsNoToken()
    {
        var options = await StartAsync("Production");

        Assert.False(options.Collection.Enabled);
        Assert.Equal("https://api.github.com/", options.GitHub.ApiBaseUrl);
        Assert.Equal(500, options.GitHub.PointReserve);
        Assert.False(options.GitHub.AllowPrivateAddresses);
    }

    [Fact]
    public async Task ProductionStartsWithCollectionEnabledAndATokenFile()
    {
        var secrets = Directory.CreateTempSubdirectory("ariadnev-secrets-");
        try
        {
            // The mounted secret is one file per setting and may end with a newline.
            await File.WriteAllTextAsync(
                Path.Combine(secrets.FullName, "Repositories__GitHub__Token"),
                DevelopmentValue + "\n",
                TestContext.Current.CancellationToken);

            var options = await StartAsync(
                "Production",
                ("Repositories:Collection:Enabled", "true"),
                ("Repositories:ExcludedRepositories:0", "standin-labs/harbor"),
                ("SecretsDirectory", secrets.FullName));

            Assert.True(options.Collection.Enabled);
            Assert.Equal(DevelopmentValue, options.GitHub.Token.Trim());
            Assert.Equal(["standin-labs/harbor"], options.ExcludedRepositories);
        }
        finally
        {
            secrets.Delete(recursive: true);
        }
    }

    private async Task<OptionsValidationException> StartupFailureAsync(
        string environment,
        (string Key, string Value) setting)
    {
        var host = Build(environment, [setting]);
        await using (host.ConfigureAwait(false))
        {
            return await Assert.ThrowsAsync<OptionsValidationException>(() =>
                host.StartAsync(TestContext.Current.CancellationToken)).ConfigureAwait(false);
        }
    }

    private async Task<RepositoriesOptions> StartAsync(string environment, params (string Key, string Value)[] settings)
    {
        var host = Build(environment, settings);
        await using (host.ConfigureAwait(false))
        {
            await host.StartAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
            var options = host.Services.GetRequiredService<IOptions<RepositoriesOptions>>().Value;
            await host.StopAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
            return options;
        }
    }

    private Microsoft.AspNetCore.Builder.WebApplication Build(string environment, (string Key, string Value)[] settings)
    {
        var values = new Dictionary<string, string?>(platform.ConnectionSettings, StringComparer.Ordinal);
        foreach (var (key, value) in settings)
        {
            values[key] = value;
        }

        return IngestionHost.Build(["--environment", environment], app =>
        {
            app.Configuration.AddInMemoryCollection(values);
            app.WebHost.UseUrls("http://127.0.0.1:0");
            app.Services.DisableBackgroundPolling();
        });
    }
}
