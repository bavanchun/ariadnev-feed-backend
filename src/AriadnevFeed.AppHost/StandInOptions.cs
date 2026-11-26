using Microsoft.Extensions.Hosting;

namespace AriadnevFeed.AppHost;

internal sealed record StandInOptions(bool UseGitHubStandIn, bool SeedFeed)
{
    public static StandInOptions Resolve(
        string[] args,
        string? hostEnvironmentName,
        Func<string, string?> getEnvironmentVariable)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);

        var useGitHubStandIn = args.Contains("--github-stand-in", StringComparer.Ordinal);
        var seedFeed = args.Contains("--seed-feed", StringComparer.Ordinal);

        var effectiveEnvironment =
            ReadNonEmpty(getEnvironmentVariable("DOTNET_ENVIRONMENT"))
            ?? ReadNonEmpty(getEnvironmentVariable("ASPNETCORE_ENVIRONMENT"))
            ?? ReadNonEmpty(hostEnvironmentName);

        var isDevelopment = string.Equals(
            effectiveEnvironment,
            Environments.Development,
            StringComparison.OrdinalIgnoreCase);

        if ((useGitHubStandIn || seedFeed) && !isDevelopment)
        {
            throw new InvalidOperationException(
                "The --github-stand-in and --seed-feed options can only be used in the Development environment.");
        }

        if (seedFeed && !useGitHubStandIn)
        {
            throw new InvalidOperationException("The --seed-feed option requires --github-stand-in.");
        }

        return new StandInOptions(useGitHubStandIn, seedFeed);
    }

    private static string? ReadNonEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
