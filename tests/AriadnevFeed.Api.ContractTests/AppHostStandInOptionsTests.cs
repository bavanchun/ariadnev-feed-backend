using System.Text.Json;
using AriadnevFeed.AppHost;
using AriadnevFeed.Tests.Support;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace AriadnevFeed.Api.ContractTests;

public sealed class AppHostStandInOptionsTests
{
    [Fact]
    public void LaunchProfileStartsStandInAndSeedFeedInDevelopment()
    {
        var launchSettingsPath = Path.Combine(
            RepositoryRoot.Find(),
            "src",
            "AriadnevFeed.AppHost",
            "Properties",
            "launchSettings.json");

        using var document = JsonDocument.Parse(File.ReadAllText(launchSettingsPath));
        var environmentVariables = document.RootElement
            .GetProperty("profiles")
            .GetProperty("http")
            .GetProperty("environmentVariables");

        var aspNetCoreEnvironment = environmentVariables.GetProperty("ASPNETCORE_ENVIRONMENT").GetString();
        var dotnetEnvironment = environmentVariables.GetProperty("DOTNET_ENVIRONMENT").GetString();

        Assert.Equal("Development", aspNetCoreEnvironment);
        Assert.Equal("Development", dotnetEnvironment);

        var env = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["ASPNETCORE_ENVIRONMENT"] = aspNetCoreEnvironment,
            ["DOTNET_ENVIRONMENT"] = dotnetEnvironment,
        };

        var hostBuilder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            EnvironmentName = dotnetEnvironment,
        });

        var standInOnly = StandInOptions.Resolve(
            ["--github-stand-in"],
            hostBuilder.Environment.EnvironmentName,
            key => env.GetValueOrDefault(key));
        Assert.True(standInOnly.UseGitHubStandIn);
        Assert.False(standInOnly.SeedFeed);

        var withSeed = StandInOptions.Resolve(
            ["--github-stand-in", "--seed-feed"],
            hostBuilder.Environment.EnvironmentName,
            key => env.GetValueOrDefault(key));
        Assert.True(withSeed.UseGitHubStandIn);
        Assert.True(withSeed.SeedFeed);
    }

    [Fact]
    public void AllowsStandInWhenOnlyAspNetCoreEnvironmentIsDevelopment()
    {
        var env = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Development",
        };

        var options = StandInOptions.Resolve(
            ["--github-stand-in", "--seed-feed"],
            Environments.Production,
            key => env.GetValueOrDefault(key));

        Assert.True(options.UseGitHubStandIn);
        Assert.True(options.SeedFeed);
    }

    [Theory]
    [InlineData("Production", "Development", "Production", "--github-stand-in")]
    [InlineData(null, "Production", "Production", "--github-stand-in")]
    [InlineData("Staging", null, "Staging", "--github-stand-in")]
    [InlineData(null, null, "Production", "--github-stand-in")]
    [InlineData("Production", "Development", "Production", "--seed-feed")]
    [InlineData(null, null, "Production", "--seed-repositories")]
    public void RefusesStandInOutsideDevelopment(
        string? dotnetEnvironment,
        string? aspNetCoreEnvironment,
        string hostEnvironmentName,
        string flag)
    {
        var env = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["DOTNET_ENVIRONMENT"] = dotnetEnvironment,
            ["ASPNETCORE_ENVIRONMENT"] = aspNetCoreEnvironment,
        };

        var error = Assert.Throws<InvalidOperationException>(() =>
            StandInOptions.Resolve([flag], hostEnvironmentName, key => env.GetValueOrDefault(key)));

        Assert.Contains("Development", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AllowsDevelopmentAdminWithGitHubStandInInDevelopment()
    {
        var env = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["DOTNET_ENVIRONMENT"] = "Development",
        };

        var options = StandInOptions.Resolve(
            ["--github-stand-in", "--seed-feed", "--dev-admin"],
            Environments.Development,
            key => env.GetValueOrDefault(key));

        Assert.True(options.UseGitHubStandIn);
        Assert.True(options.SeedFeed);
        Assert.True(options.DevelopmentAdmin);
    }

    [Theory]
    [InlineData("Production", null, "Production")]
    [InlineData(null, "Staging", "Staging")]
    [InlineData(null, null, "Production")]
    [InlineData("Production", "Development", "Development")]
    public void RefusesDevelopmentAdminOutsideDevelopment(
        string? dotnetEnvironment,
        string? aspNetCoreEnvironment,
        string hostEnvironmentName)
    {
        var env = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["DOTNET_ENVIRONMENT"] = dotnetEnvironment,
            ["ASPNETCORE_ENVIRONMENT"] = aspNetCoreEnvironment,
        };

        var error = Assert.Throws<InvalidOperationException>(() =>
            StandInOptions.Resolve(
                ["--github-stand-in", "--dev-admin"],
                hostEnvironmentName,
                key => env.GetValueOrDefault(key)));

        Assert.Contains("--dev-admin", error.Message, StringComparison.Ordinal);
        Assert.Contains("Development", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RefusesDevelopmentAdminWithoutGitHubStandInInDevelopment()
    {
        var env = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["DOTNET_ENVIRONMENT"] = "Development",
        };

        var error = Assert.Throws<InvalidOperationException>(() =>
            StandInOptions.Resolve(["--dev-admin"], Environments.Development, key => env.GetValueOrDefault(key)));

        Assert.Contains("--github-stand-in", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RefusesSeedFeedWithoutGitHubStandInInDevelopment()
    {
        var env = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["DOTNET_ENVIRONMENT"] = "Development",
        };

        var error = Assert.Throws<InvalidOperationException>(() =>
            StandInOptions.Resolve(["--seed-feed"], Environments.Development, key => env.GetValueOrDefault(key)));

        Assert.Contains("--github-stand-in", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SeedsRepositoriesOnlyWithTheGitHubStandIn()
    {
        var seeded = StandInOptions.Resolve(
            ["--github-stand-in", "--seed-repositories"], Environments.Development, _ => null);
        Assert.True(seeded.SeedRepositories);

        var error = Assert.Throws<InvalidOperationException>(() =>
            StandInOptions.Resolve(["--seed-repositories"], Environments.Development, _ => null));
        Assert.Contains("--github-stand-in", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AllowsDefaultStartupWithoutStandInFlagsOutsideDevelopment()
    {
        var env = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["DOTNET_ENVIRONMENT"] = "Production",
        };

        var options = StandInOptions.Resolve([], Environments.Production, key => env.GetValueOrDefault(key));

        Assert.False(options.UseGitHubStandIn);
        Assert.False(options.SeedFeed);
        Assert.False(options.DevelopmentAdmin);
    }
}
