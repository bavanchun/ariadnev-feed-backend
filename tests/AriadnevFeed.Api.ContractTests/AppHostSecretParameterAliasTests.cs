using AriadnevFeed.AppHost;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace AriadnevFeed.Api.ContractTests;

public sealed class AppHostSecretParameterAliasTests
{
    [Fact]
    public void PopulatesMissingParametersFromUnderscoreAliasesWhenUnset()
    {
        var configuration = new ConfigurationManager();
        var env = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Parameters__web_client_secret"] = "alias-web-value",
            ["Parameters__github_client_id"] = "alias-gh-id",
            ["Parameters__github_client_secret"] = "alias-gh-secret",
            ["Parameters__github_api_token"] = "alias-api-value",
        };

        SecretParameterAliases.Apply(configuration, key => env.GetValueOrDefault(key));

        Assert.Equal("alias-web-value", configuration["Parameters:web-client-secret"]);
        Assert.Equal("alias-gh-id", configuration["Parameters:github-client-id"]);
        Assert.Equal("alias-gh-secret", configuration["Parameters:github-client-secret"]);
        Assert.Equal("alias-api-value", configuration["Parameters:github-api-token"]);
    }

    [Fact]
    public void FallsBackToVaultStyleEnvironmentVariablesWhenUnderscoreAliasesAreMissing()
    {
        var configuration = new ConfigurationManager();
        var env = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Parameters__web_client_secret"] = "   ",
            ["ARIADNEV_WEB_CLIENT_SECRET"] = "vault-web-value",
            ["GITHUB_OAUTH_CLIENT_ID"] = "vault-gh-id",
            ["GITHUB_OAUTH_CLIENT_SECRET"] = "vault-gh-secret",
            ["GITHUB_API_TOKEN"] = "vault-api-value",
        };

        SecretParameterAliases.Apply(configuration, key => env.GetValueOrDefault(key));

        Assert.Equal("vault-web-value", configuration["Parameters:web-client-secret"]);
        Assert.Equal("vault-gh-id", configuration["Parameters:github-client-id"]);
        Assert.Equal("vault-gh-secret", configuration["Parameters:github-client-secret"]);
        Assert.Equal("vault-api-value", configuration["Parameters:github-api-token"]);
    }

    [Fact]
    public void PrefersUnderscoreAliasOverVaultFallbackAndNeverOverwritesExistingParameter()
    {
        var configuration = new ConfigurationManager();
        configuration.AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Parameters:web-client-secret"] = "existing-user-secret",
        });

        var env = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Parameters__web_client_secret"] = "alias-should-not-override",
            ["ARIADNEV_WEB_CLIENT_SECRET"] = "vault-should-not-override",
            ["Parameters__github_client_id"] = "underscore-wins",
            ["GITHUB_OAUTH_CLIENT_ID"] = "vault-loses",
        };

        SecretParameterAliases.Apply(configuration, key => env.GetValueOrDefault(key));

        Assert.Equal("existing-user-secret", configuration["Parameters:web-client-secret"]);
        Assert.Equal("underscore-wins", configuration["Parameters:github-client-id"]);
        Assert.Null(configuration["Parameters:github-client-secret"]);
    }
}
