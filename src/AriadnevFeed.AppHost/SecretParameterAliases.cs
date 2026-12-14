using Microsoft.Extensions.Configuration;

namespace AriadnevFeed.AppHost;

internal static class SecretParameterAliases
{
    private static readonly (string ParameterKey, string[] EnvironmentVariables)[] Mappings =
    [
        ("Parameters:web-client-secret", ["Parameters__web_client_secret", "ARIADNEV_WEB_CLIENT_SECRET"]),
        ("Parameters:github-client-id", ["Parameters__github_client_id", "GITHUB_OAUTH_CLIENT_ID"]),
        ("Parameters:github-client-secret", ["Parameters__github_client_secret", "GITHUB_OAUTH_CLIENT_SECRET"]),
        ("Parameters:github-api-token", ["Parameters__github_api_token", "GITHUB_API_TOKEN"]),
    ];

    public static void Apply(IConfigurationManager configuration, Func<string, string?> getEnvironmentVariable)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);

        var fallbacks = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (parameterKey, envVars) in Mappings)
        {
            if (!string.IsNullOrWhiteSpace(configuration[parameterKey]))
            {
                continue;
            }

            foreach (var envVar in envVars)
            {
                var value = getEnvironmentVariable(envVar);
                if (!string.IsNullOrWhiteSpace(value))
                {
                    fallbacks[parameterKey] = value;
                    break;
                }
            }
        }

        if (fallbacks.Count > 0)
        {
            configuration.AddInMemoryCollection(fallbacks);
        }
    }
}
