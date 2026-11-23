namespace AriadnevFeed.Domain.Ingestion;

public sealed class FeedSource
{
    public const int MaxKeyLength = 100;
    public const int MaxNameLength = 200;

    public static readonly TimeSpan MinPollInterval = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan MaxPollInterval = TimeSpan.FromHours(24);
    public static readonly TimeSpan MaxFailureBackoff = TimeSpan.FromHours(6);

    private FeedSource(
        Guid id,
        string key,
        string name,
        Uri feedUrl,
        Uri siteUrl,
        string language,
        TimeSpan pollInterval,
        bool enabled,
        bool excerptPermitted,
        int excerptMaxLength,
        string? etag,
        DateTimeOffset? lastModified,
        DateTimeOffset nextFetchAt,
        int consecutiveFailures)
    {
        Id = id;
        Key = key;
        Name = name;
        FeedUrl = feedUrl;
        SiteUrl = siteUrl;
        Language = language;
        PollInterval = pollInterval;
        Enabled = enabled;
        ExcerptPermitted = excerptPermitted;
        ExcerptMaxLength = excerptMaxLength;
        ETag = etag;
        LastModified = lastModified;
        NextFetchAt = nextFetchAt;
        ConsecutiveFailures = consecutiveFailures;
    }

    public Guid Id { get; }
    public string Key { get; }
    public string Name { get; private set; }
    public Uri FeedUrl { get; private set; }
    public Uri SiteUrl { get; private set; }
    public string Language { get; private set; }
    public TimeSpan PollInterval { get; private set; }
    public bool Enabled { get; private set; }
    public bool ExcerptPermitted { get; private set; }
    public int ExcerptMaxLength { get; private set; }
    public string? ETag { get; private set; }
    public DateTimeOffset? LastModified { get; private set; }
    public DateTimeOffset NextFetchAt { get; private set; }
    public int ConsecutiveFailures { get; private set; }

    public static FeedSource Create(
        Guid id,
        string key,
        string name,
        Uri feedUrl,
        Uri siteUrl,
        string language,
        TimeSpan pollInterval,
        DateTimeOffset now,
        bool enabled = true,
        bool excerptPermitted = true,
        int excerptMaxLength = SourceEntry.MaxExcerptLength)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("Source identifier cannot be empty.", nameof(id));
        }

        var validatedKey = ValidateKey(key, nameof(key));
        var validatedName = ValidateName(name, nameof(name));
        var validatedFeedUrl = ValidateHttpUri(feedUrl, nameof(feedUrl));
        var validatedSiteUrl = ValidateHttpUri(siteUrl, nameof(siteUrl));
        var validatedLanguage = FeedLanguages.RequireConfigured(language, nameof(language));
        ValidatePollInterval(pollInterval, nameof(pollInterval));
        var validatedExcerptMaxLength = ValidateExcerptMaxLength(excerptPermitted, excerptMaxLength, nameof(excerptMaxLength));

        return new FeedSource(
            id,
            validatedKey,
            validatedName,
            validatedFeedUrl,
            validatedSiteUrl,
            validatedLanguage,
            pollInterval,
            enabled,
            excerptPermitted,
            validatedExcerptMaxLength,
            etag: null,
            lastModified: null,
            nextFetchAt: now.ToUniversalTime(),
            consecutiveFailures: 0);
    }

    public static FeedSource Reconstitute(
        Guid id,
        string key,
        string name,
        Uri feedUrl,
        Uri siteUrl,
        string language,
        TimeSpan pollInterval,
        bool enabled,
        bool excerptPermitted,
        int excerptMaxLength,
        string? etag,
        DateTimeOffset? lastModified,
        DateTimeOffset nextFetchAt,
        int consecutiveFailures)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("Source identifier cannot be empty.", nameof(id));
        }

        if (consecutiveFailures < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(consecutiveFailures), "Consecutive failures cannot be negative.");
        }

        return new FeedSource(
            id,
            ValidateKey(key, nameof(key)),
            ValidateName(name, nameof(name)),
            ValidateHttpUri(feedUrl, nameof(feedUrl)),
            ValidateHttpUri(siteUrl, nameof(siteUrl)),
            FeedLanguages.RequireConfigured(language, nameof(language)),
            ValidatePollInterval(pollInterval, nameof(pollInterval)),
            enabled,
            excerptPermitted,
            ValidateExcerptMaxLength(excerptPermitted, excerptMaxLength, nameof(excerptMaxLength)),
            NormalizeETag(etag),
            lastModified?.ToUniversalTime(),
            nextFetchAt.ToUniversalTime(),
            consecutiveFailures);
    }

    public static bool IsValidKey(string? key)
    {
        if (string.IsNullOrEmpty(key) || key.Length > MaxKeyLength)
        {
            return false;
        }

        var previousWasHyphen = true;
        foreach (var ch in key)
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9'))
            {
                previousWasHyphen = false;
                continue;
            }

            if (ch == '-' && !previousWasHyphen)
            {
                previousWasHyphen = true;
                continue;
            }

            return false;
        }

        return !previousWasHyphen;
    }

    public static TimeSpan ComputeFailureBackoff(TimeSpan pollInterval, int consecutiveFailures)
    {
        ValidatePollInterval(pollInterval, nameof(pollInterval));
        if (consecutiveFailures < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(consecutiveFailures), "Consecutive failures cannot be negative.");
        }

        var maxTicks = MaxFailureBackoff.Ticks;
        var currentTicks = pollInterval.Ticks;
        if (currentTicks >= maxTicks)
        {
            return MaxFailureBackoff;
        }

        for (var i = 0; i < consecutiveFailures; i++)
        {
            if (currentTicks >= maxTicks / 2)
            {
                return MaxFailureBackoff;
            }

            currentTicks *= 2;
        }

        return TimeSpan.FromTicks(Math.Min(currentTicks, maxTicks));
    }

    public void ApplyConfiguration(
        string name,
        Uri feedUrl,
        Uri siteUrl,
        string language,
        TimeSpan pollInterval,
        bool enabled,
        bool excerptPermitted,
        int excerptMaxLength,
        DateTimeOffset now)
    {
        var wasEnabled = Enabled;
        var validatedFeedUrl = ValidateHttpUri(feedUrl, nameof(feedUrl));

        Name = ValidateName(name, nameof(name));
        if (!Uri.Equals(FeedUrl, validatedFeedUrl))
        {
            FeedUrl = validatedFeedUrl;
            ETag = null;
            LastModified = null;
        }

        SiteUrl = ValidateHttpUri(siteUrl, nameof(siteUrl));
        Language = FeedLanguages.RequireConfigured(language, nameof(language));
        PollInterval = ValidatePollInterval(pollInterval, nameof(pollInterval));
        ExcerptPermitted = excerptPermitted;
        ExcerptMaxLength = ValidateExcerptMaxLength(excerptPermitted, excerptMaxLength, nameof(excerptMaxLength));
        Enabled = enabled;

        if (!wasEnabled && enabled)
        {
            NextFetchAt = now.ToUniversalTime();
        }
    }

    public void Disable() => Enabled = false;

    public void UpdateValidators(string? etag, DateTimeOffset? lastModified)
    {
        ETag = NormalizeETag(etag);
        LastModified = lastModified?.ToUniversalTime();
    }

    public void ScheduleAfterSuccess(DateTimeOffset now)
    {
        ConsecutiveFailures = 0;
        NextFetchAt = now.ToUniversalTime() + PollInterval;
    }

    public void ScheduleAfterFailure(DateTimeOffset now)
    {
        ConsecutiveFailures++;
        NextFetchAt = now.ToUniversalTime() + ComputeFailureBackoff(PollInterval, ConsecutiveFailures);
    }

    public void ReserveForFetch(DateTimeOffset now, TimeSpan leaseDuration)
    {
        if (leaseDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(leaseDuration), "Lease duration must be positive.");
        }

        NextFetchAt = now.ToUniversalTime() + leaseDuration;
    }

    private static string ValidateKey(string key, string paramName)
    {
        if (!IsValidKey(key))
        {
            throw new ArgumentException("Source key must be non-empty lowercase kebab-case.", paramName);
        }

        return key;
    }

    private static string ValidateName(string name, string paramName)
    {
        var trimmed = SourceEntry.NormalizeWhitespace(name);
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > MaxNameLength)
        {
            throw new ArgumentException("Source name must be between 1 and 200 characters.", paramName);
        }

        return trimmed;
    }

    private static Uri ValidateHttpUri(Uri url, string paramName)
    {
        ArgumentNullException.ThrowIfNull(url, paramName);
        if (!url.IsAbsoluteUri ||
            (!string.Equals(url.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(url.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) ||
            string.IsNullOrWhiteSpace(url.Host))
        {
            throw new ArgumentException("URL must be an absolute HTTP or HTTPS URI.", paramName);
        }

        return url;
    }

    private static TimeSpan ValidatePollInterval(TimeSpan pollInterval, string paramName)
    {
        if (pollInterval < MinPollInterval || pollInterval > MaxPollInterval)
        {
            throw new ArgumentOutOfRangeException(paramName, "Poll interval must be between 15 minutes and 24 hours.");
        }

        return pollInterval;
    }

    private static int ValidateExcerptMaxLength(bool excerptPermitted, int excerptMaxLength, string paramName)
    {
        if (excerptMaxLength < 0 || excerptMaxLength > SourceEntry.MaxExcerptLength)
        {
            throw new ArgumentOutOfRangeException(paramName, "Excerpt max length must be between 0 and 500 characters.");
        }

        if (excerptPermitted && excerptMaxLength == 0)
        {
            throw new ArgumentOutOfRangeException(paramName, "Excerpt max length must be at least 1 when excerpts are permitted.");
        }

        return excerptMaxLength;
    }

    private static string? NormalizeETag(string? etag) =>
        string.IsNullOrWhiteSpace(etag) ? null : etag.Trim();
}
