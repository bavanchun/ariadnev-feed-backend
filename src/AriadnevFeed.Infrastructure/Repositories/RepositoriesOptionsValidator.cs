using AriadnevFeed.Application.Repositories;
using AriadnevFeed.Domain.Repositories;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace AriadnevFeed.Infrastructure.Repositories;

internal sealed class RepositoriesOptionsValidator(IHostEnvironment environment) : IValidateOptions<RepositoriesOptions>
{
    public ValidateOptionsResult Validate(string? name, RepositoriesOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var errors = new List<string>();
        ValidateDestination(options.GitHub, errors);
        ValidateToken(options, errors);
        ValidateLimits(options.GitHub, errors);
        ValidateExclusions(options.ExcludedRepositories, errors);
        ValidateArchive(options.Archive, errors);
        ValidateTracking(options.Discovery, options.Eviction, errors);

        return errors.Count > 0
            ? ValidateOptionsResult.Fail(errors)
            : ValidateOptionsResult.Success;
    }

    private void ValidateDestination(GitHubOptions gitHub, List<string> errors)
    {
        var isDevelopment = environment.IsDevelopment();
        if (gitHub.AllowPrivateAddresses && !isDevelopment)
        {
            errors.Add("Repositories:GitHub:AllowPrivateAddresses cannot be enabled outside the Development environment.");
        }

        // The token goes to this address, so outside Development it is GitHub and nothing else.
        if (!isDevelopment && !string.Equals(gitHub.ApiBaseUrl, GitHubOptions.PublicApiBaseUrl, StringComparison.Ordinal))
        {
            errors.Add($"Repositories:GitHub:ApiBaseUrl must be '{GitHubOptions.PublicApiBaseUrl}' outside the Development environment.");
        }
        else if (!Uri.TryCreate(gitHub.ApiBaseUrl, UriKind.Absolute, out var uri) ||
                 (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal) &&
                  !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal)))
        {
            errors.Add("Repositories:GitHub:ApiBaseUrl must be an absolute HTTP or HTTPS URL.");
        }
    }

    private static void ValidateToken(RepositoriesOptions options, List<string> errors)
    {
        var token = options.GitHub.Token.Trim();
        if (options.Collection.Enabled && token.Length == 0)
        {
            errors.Add("Repositories:GitHub:Token is required when Repositories:Collection:Enabled is true.");
        }
        else if (token.Any(character => character is <= ' ' or > '~'))
        {
            errors.Add("Repositories:GitHub:Token may hold only visible ASCII characters.");
        }
    }

    private static void ValidateLimits(GitHubOptions gitHub, List<string> errors)
    {
        if (gitHub.PointReserve is < 0 or >= 5000)
        {
            errors.Add("Repositories:GitHub:PointReserve must be between 0 and 4999.");
        }

        if (gitHub.ConnectTimeout <= TimeSpan.Zero)
        {
            errors.Add("Repositories:GitHub:ConnectTimeout must be greater than zero.");
        }

        if (gitHub.RequestTimeout <= TimeSpan.Zero || gitHub.RequestTimeout < gitHub.ConnectTimeout)
        {
            errors.Add("Repositories:GitHub:RequestTimeout must be greater than or equal to ConnectTimeout.");
        }

        if (gitHub.MaxResponseBytes is <= 0 or > GitHubOptions.DefaultMaxResponseBytes)
        {
            errors.Add("Repositories:GitHub:MaxResponseBytes must be between 1 byte and 5 MiB.");
        }
    }

    private void ValidateArchive(RepositoryArchiveOptions archive, List<string> errors)
    {
        var isDevelopment = environment.IsDevelopment();
        if (archive.AllowPrivateAddresses && !isDevelopment)
        {
            errors.Add("Repositories:Archive:AllowPrivateAddresses cannot be enabled outside the Development environment.");
        }

        if (!isDevelopment && !string.Equals(archive.BaseUrl, RepositoryArchiveOptions.PublicBaseUrl, StringComparison.Ordinal))
        {
            errors.Add($"Repositories:Archive:BaseUrl must be '{RepositoryArchiveOptions.PublicBaseUrl}' outside the Development environment.");
        }
        else if (!Uri.TryCreate(archive.BaseUrl, UriKind.Absolute, out var uri) ||
                 (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal) &&
                  !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal)))
        {
            errors.Add("Repositories:Archive:BaseUrl must be an absolute HTTP or HTTPS URL.");
        }

        if (archive.MaxFileBytes <= 0 || archive.ConnectTimeout <= TimeSpan.Zero || archive.FileTimeout < archive.ConnectTimeout)
        {
            errors.Add("Repositories:Archive needs a positive size limit and a file timeout no shorter than the connect timeout.");
        }
    }

    private static void ValidateTracking(DiscoveryCriteria discovery, EvictionRule eviction, List<string> errors)
    {
        int[] discoveryValues =
        [
            discovery.RecentCreatedWithinDays, discovery.RecentMinimumStars, discovery.EstablishedMinimumStars,
            discovery.EstablishedPushedWithinDays, discovery.ArchiveMinimumWatchEvents, discovery.ArchiveMinimumStars,
            discovery.Cap,
        ];
        if (discoveryValues.Any(value => value <= 0))
        {
            errors.Add("Every Repositories:Discovery number must be greater than zero.");
        }

        // Displacement and eviction measure a gain, which needs that many days of history.
        if (eviction.GainWindowDays <= 0 || eviction.PauseBelowGain < 0 ||
            eviction.DisplaceAfterDays < eviction.GainWindowDays || eviction.PauseAfterDays < eviction.GainWindowDays)
        {
            errors.Add("Repositories:Eviction needs a positive gain window that no tracking age is shorter than.");
        }
    }

    private static void ValidateExclusions(IList<string> excluded, List<string> errors)
    {
        foreach (var entry in excluded)
        {
            var parts = entry?.Split('/');
            if (parts is not { Length: 2 } || !RepositoryFullName.TryCreate(parts[0], parts[1], out _))
            {
                errors.Add($"Repositories:ExcludedRepositories entry '{entry}' must be an owner/name pair.");
            }
        }
    }
}
