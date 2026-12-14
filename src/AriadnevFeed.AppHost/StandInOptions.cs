using Microsoft.Extensions.Hosting;

namespace AriadnevFeed.AppHost;

internal sealed record StandInOptions(bool UseGitHubStandIn, bool SeedFeed, bool DevelopmentAdmin, bool SeedRepositories = false)
{
    public const string GitHubStandInFlag = "--github-stand-in";
    public const string SeedFeedFlag = "--seed-feed";
    public const string DevelopmentAdminFlag = "--dev-admin";
    public const string SeedRepositoriesFlag = "--seed-repositories";

    /// <summary>The stand-in's development admin account, the one the API may give the admin role.</summary>
    public const long DevelopmentAdminGitHubId = 900002;

    public static StandInOptions Resolve(
        string[] args,
        string? hostEnvironmentName,
        Func<string, string?> getEnvironmentVariable)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);

        var useGitHubStandIn = args.Contains(GitHubStandInFlag, StringComparer.Ordinal);
        var seedFeed = args.Contains(SeedFeedFlag, StringComparer.Ordinal);
        var developmentAdmin = args.Contains(DevelopmentAdminFlag, StringComparer.Ordinal);
        var seedRepositories = args.Contains(SeedRepositoriesFlag, StringComparer.Ordinal);

        var effectiveEnvironment =
            ReadNonEmpty(getEnvironmentVariable("DOTNET_ENVIRONMENT"))
            ?? ReadNonEmpty(getEnvironmentVariable("ASPNETCORE_ENVIRONMENT"))
            ?? ReadNonEmpty(hostEnvironmentName);

        var isDevelopment = string.Equals(
            effectiveEnvironment,
            Environments.Development,
            StringComparison.OrdinalIgnoreCase);

        if ((useGitHubStandIn || seedFeed || developmentAdmin || seedRepositories) && !isDevelopment)
        {
            throw new InvalidOperationException(
                "The --github-stand-in, --seed-feed, --seed-repositories and --dev-admin options can only be used in the Development environment.");
        }

        if (seedFeed && !useGitHubStandIn)
        {
            throw new InvalidOperationException("The --seed-feed option requires --github-stand-in.");
        }

        if (developmentAdmin && !useGitHubStandIn)
        {
            throw new InvalidOperationException("The --dev-admin option requires --github-stand-in.");
        }

        if (seedRepositories && !useGitHubStandIn)
        {
            throw new InvalidOperationException("The --seed-repositories option requires --github-stand-in.");
        }

        return new StandInOptions(useGitHubStandIn, seedFeed, developmentAdmin, seedRepositories);
    }

    private static string? ReadNonEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
