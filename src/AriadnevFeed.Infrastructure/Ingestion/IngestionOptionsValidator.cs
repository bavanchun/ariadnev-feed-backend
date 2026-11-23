using System.Globalization;
using AriadnevFeed.Domain.Ingestion;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace AriadnevFeed.Infrastructure.Ingestion;

internal sealed class IngestionOptionsValidator(IHostEnvironment environment) : IValidateOptions<IngestionOptions>
{
    public ValidateOptionsResult Validate(string? name, IngestionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var errors = new List<string>();
        ValidateGlobalOptions(options, errors);

        var keys = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < options.Sources.Count; index++)
        {
            ValidateSource(options.Sources[index], index, keys, errors);
        }

        return errors.Count > 0
            ? ValidateOptionsResult.Fail(errors)
            : ValidateOptionsResult.Success;
    }

    private void ValidateGlobalOptions(IngestionOptions options, List<string> errors)
    {
        if (options.AllowPrivateAddresses && !environment.IsDevelopment())
        {
            errors.Add("Ingestion:AllowPrivateAddresses cannot be enabled outside the Development environment.");
        }

        if (options.PollTick <= TimeSpan.Zero)
        {
            errors.Add("Ingestion:PollTick must be greater than zero.");
        }

        if (options.BatchSize is < 1 or > 100)
        {
            errors.Add("Ingestion:BatchSize must be between 1 and 100.");
        }

        if (options.ConnectTimeout <= TimeSpan.Zero)
        {
            errors.Add("Ingestion:ConnectTimeout must be greater than zero.");
        }

        if (options.FetchTimeout <= TimeSpan.Zero || options.FetchTimeout < options.ConnectTimeout)
        {
            errors.Add("Ingestion:FetchTimeout must be greater than or equal to ConnectTimeout.");
        }

        if (options.MaxRedirects is < 0 or > 10)
        {
            errors.Add("Ingestion:MaxRedirects must be between 0 and 10.");
        }

        if (options.MaxResponseBytes is <= 0 or > IngestionOptions.DefaultMaxResponseBytes)
        {
            errors.Add("Ingestion:MaxResponseBytes must be between 1 byte and 2 MiB.");
        }
    }

    private static void ValidateSource(
        ConfiguredFeedSourceOptions source,
        int index,
        HashSet<string> keys,
        List<string> errors)
    {
        var prefix = string.Create(CultureInfo.InvariantCulture, $"Ingestion:Sources[{index}]");
        if (source is null)
        {
            errors.Add($"{prefix} cannot be null.");
            return;
        }

        ValidateSourceIdentity(source, prefix, keys, errors);
        ValidateSourceLimits(source, prefix, errors);
        ValidateSourceApproval(source, prefix, errors);
    }

    private static void ValidateSourceIdentity(
        ConfiguredFeedSourceOptions source,
        string prefix,
        HashSet<string> keys,
        List<string> errors)
    {
        if (!FeedSource.IsValidKey(source.Key))
        {
            errors.Add($"{prefix}:Key must be non-empty lowercase kebab-case.");
        }
        else if (!keys.Add(source.Key))
        {
            errors.Add($"{prefix}:Key '{source.Key}' is duplicated.");
        }

        var normalizedName = SourceEntry.NormalizeWhitespace(source.Name);
        if (string.IsNullOrEmpty(normalizedName) || normalizedName.Length > FeedSource.MaxNameLength)
        {
            errors.Add($"{prefix}:Name must be between 1 and 200 characters.");
        }

        if (!IsValidHttpUrl(source.FeedUrl))
        {
            errors.Add($"{prefix}:FeedUrl must be an absolute HTTP or HTTPS URL.");
        }

        if (!IsValidHttpUrl(source.SiteUrl))
        {
            errors.Add($"{prefix}:SiteUrl must be an absolute HTTP or HTTPS URL.");
        }

        if (!FeedLanguages.TryNormalizeConfigured(source.Language, out _))
        {
            errors.Add($"{prefix}:Language must be 'vi' or 'en'.");
        }
    }

    private static void ValidateSourceLimits(
        ConfiguredFeedSourceOptions source,
        string prefix,
        List<string> errors)
    {
        var pollInterval = TimeSpan.FromMinutes(source.PollIntervalMinutes);
        if (pollInterval < FeedSource.MinPollInterval || pollInterval > FeedSource.MaxPollInterval)
        {
            errors.Add($"{prefix}:PollIntervalMinutes must be between 15 and 1440.");
        }

        if (source.ExcerptMaxLength is < 0 or > SourceEntry.MaxExcerptLength)
        {
            errors.Add($"{prefix}:ExcerptMaxLength must be between 0 and 500.");
        }
        else if (source.ExcerptPermitted && source.ExcerptMaxLength == 0)
        {
            errors.Add($"{prefix}:ExcerptMaxLength must be at least 1 when ExcerptPermitted is true.");
        }
    }

    private static void ValidateSourceApproval(
        ConfiguredFeedSourceOptions source,
        string prefix,
        List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(source.ApprovedOn) ||
            !DateOnly.TryParseExact(source.ApprovedOn.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            errors.Add($"{prefix}:ApprovedOn is required and must be an ISO date (yyyy-MM-dd).");
        }

        if (string.IsNullOrWhiteSpace(source.Licence))
        {
            errors.Add($"{prefix}:Licence is required (SPDX identifier or 'terms').");
        }

        if (!IsValidHttpUrl(source.TermsUrl))
        {
            errors.Add($"{prefix}:TermsUrl is required and must be an absolute HTTP or HTTPS URL.");
        }
    }

    private static bool IsValidHttpUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) &&
               (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) &&
               !string.IsNullOrWhiteSpace(uri.Host);
    }
}
