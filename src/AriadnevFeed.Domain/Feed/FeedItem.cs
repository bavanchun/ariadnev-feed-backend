namespace AriadnevFeed.Domain.Feed;

public sealed class FeedItem
{
    public const int MaxExternalIdLength = FeedEntryLimits.MaxExternalIdLength;
    public const int MaxTitleLength = FeedEntryLimits.MaxTitleLength;
    public const int MaxExcerptLength = FeedEntryLimits.MaxExcerptLength;
    public const int MaxUrlLength = FeedEntryLimits.MaxOriginalUrlLength;
    public const int MaxContentHashLength = FeedEntryLimits.MaxContentHashLength;

    public static readonly TimeSpan MaxFutureClockSkew = TimeSpan.FromHours(1);

    private FeedItem(
        Guid id,
        Guid sourceId,
        string externalId,
        string title,
        Uri originalUrl,
        string? excerpt,
        string language,
        DateTimeOffset? publishedAt,
        DateTimeOffset listedAt,
        string contentHash,
        DateTimeOffset observedAt,
        DateTimeOffset createdAt,
        DateTimeOffset updatedAt)
    {
        Id = id;
        SourceId = sourceId;
        ExternalId = externalId;
        Title = title;
        OriginalUrl = originalUrl;
        Excerpt = excerpt;
        Language = language;
        PublishedAt = publishedAt;
        ListedAt = listedAt;
        ContentHash = contentHash;
        ObservedAt = observedAt;
        CreatedAt = createdAt;
        UpdatedAt = updatedAt;
    }

    public Guid Id { get; }
    public Guid SourceId { get; }
    public string ExternalId { get; }
    public string Title { get; private set; }
    public Uri OriginalUrl { get; private set; }
    public string? Excerpt { get; private set; }
    public string Language { get; private set; }
    public DateTimeOffset? PublishedAt { get; private set; }
    public DateTimeOffset ListedAt { get; }
    public string ContentHash { get; private set; }
    public DateTimeOffset ObservedAt { get; private set; }
    public DateTimeOffset CreatedAt { get; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public static DateTimeOffset? NormalizePublishedAt(DateTimeOffset? publishedAt, DateTimeOffset observedAt)
    {
        if (publishedAt is null || publishedAt.Value == DateTimeOffset.MinValue)
        {
            return null;
        }

        var publishedUtc = publishedAt.Value.ToUniversalTime();
        var maxAllowed = observedAt.ToUniversalTime() + MaxFutureClockSkew;
        return publishedUtc > maxAllowed ? null : publishedUtc;
    }

    public static DateTimeOffset ComputeListedAt(DateTimeOffset? publishedAt, DateTimeOffset observedAt)
    {
        var observedUtc = observedAt.ToUniversalTime();
        return NormalizePublishedAt(publishedAt, observedUtc) ?? observedUtc;
    }

    public static FeedItem Create(
        Guid id,
        Guid sourceId,
        string externalId,
        string title,
        Uri originalUrl,
        string? excerpt,
        string language,
        DateTimeOffset? publishedAt,
        string contentHash,
        DateTimeOffset observedAt,
        DateTimeOffset createdAt)
    {
        ValidateId(id, nameof(id), "Item identifier cannot be empty.");
        ValidateId(sourceId, nameof(sourceId), "Source identifier cannot be empty.");

        var observedUtc = observedAt.ToUniversalTime();
        var createdUtc = createdAt.ToUniversalTime();
        var normalizedPublishedAt = NormalizePublishedAt(publishedAt, observedUtc);
        var listedAt = normalizedPublishedAt ?? observedUtc;

        return new FeedItem(
            id,
            sourceId,
            ValidateRequiredText(externalId, MaxExternalIdLength, nameof(externalId)),
            ValidateRequiredText(title, MaxTitleLength, nameof(title)),
            ValidateHttpUri(originalUrl, nameof(originalUrl)),
            ValidateOptionalExcerpt(excerpt, nameof(excerpt)),
            ValidateLanguage(language, nameof(language)),
            normalizedPublishedAt,
            listedAt,
            ValidateRequiredText(contentHash, MaxContentHashLength, nameof(contentHash)),
            observedUtc,
            createdUtc,
            createdUtc);
    }

    public static FeedItem Reconstitute(
        Guid id,
        Guid sourceId,
        string externalId,
        string title,
        Uri originalUrl,
        string? excerpt,
        string language,
        DateTimeOffset? publishedAt,
        DateTimeOffset listedAt,
        string contentHash,
        DateTimeOffset observedAt,
        DateTimeOffset createdAt,
        DateTimeOffset updatedAt)
    {
        ValidateId(id, nameof(id), "Item identifier cannot be empty.");
        ValidateId(sourceId, nameof(sourceId), "Source identifier cannot be empty.");

        return new FeedItem(
            id,
            sourceId,
            ValidateRequiredText(externalId, MaxExternalIdLength, nameof(externalId)),
            ValidateRequiredText(title, MaxTitleLength, nameof(title)),
            ValidateHttpUri(originalUrl, nameof(originalUrl)),
            ValidateOptionalExcerpt(excerpt, nameof(excerpt)),
            ValidateLanguage(language, nameof(language)),
            publishedAt?.ToUniversalTime(),
            listedAt.ToUniversalTime(),
            ValidateRequiredText(contentHash, MaxContentHashLength, nameof(contentHash)),
            observedAt.ToUniversalTime(),
            createdAt.ToUniversalTime(),
            updatedAt.ToUniversalTime());
    }

    public bool ApplyRevision(FeedItemRevision revision, DateTimeOffset updatedAt)
    {
        ArgumentNullException.ThrowIfNull(revision);

        var revisionObservedUtc = revision.ObservedAt.ToUniversalTime();
        var validatedHash = ValidateRequiredText(revision.ContentHash, MaxContentHashLength, nameof(revision));
        if (revisionObservedUtc <= ObservedAt ||
            string.Equals(validatedHash, ContentHash, StringComparison.Ordinal))
        {
            return false;
        }

        var validatedTitle = ValidateRequiredText(revision.Title, MaxTitleLength, nameof(revision));
        var validatedUrl = ValidateHttpUri(revision.OriginalUrl, nameof(revision));
        var validatedExcerpt = ValidateOptionalExcerpt(revision.Excerpt, nameof(revision));
        var validatedLanguage = ValidateLanguage(revision.Language, nameof(revision));
        var normalizedPublishedAt = NormalizePublishedAt(revision.PublishedAt, revisionObservedUtc);

        Title = validatedTitle;
        OriginalUrl = validatedUrl;
        Excerpt = validatedExcerpt;
        Language = validatedLanguage;
        PublishedAt = normalizedPublishedAt;
        ContentHash = validatedHash;
        ObservedAt = revisionObservedUtc;
        UpdatedAt = updatedAt.ToUniversalTime();
        return true;
    }

    private static void ValidateId(Guid id, string paramName, string message)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException(message, paramName);
        }
    }

    private static string ValidateRequiredText(string value, int maxLength, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("Value cannot be empty.", paramName);
        }

        var trimmed = value.Trim();
        if (trimmed.Length > maxLength)
        {
            throw new ArgumentException($"Value cannot exceed {maxLength} characters.", paramName);
        }

        return trimmed;
    }

    private static string? ValidateOptionalExcerpt(string? value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        if (trimmed.Length > MaxExcerptLength)
        {
            throw new ArgumentException($"Excerpt cannot exceed {MaxExcerptLength} characters.", paramName);
        }

        return trimmed;
    }

    private static Uri ValidateHttpUri(Uri url, string paramName)
    {
        ArgumentNullException.ThrowIfNull(url, paramName);
        if (!url.IsAbsoluteUri ||
            (!string.Equals(url.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(url.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) ||
            string.IsNullOrWhiteSpace(url.Host) ||
            url.AbsoluteUri.Length > MaxUrlLength)
        {
            throw new ArgumentException("Original URL must be an absolute HTTP or HTTPS URI.", paramName);
        }

        return url;
    }

    private static string ValidateLanguage(string language, string paramName)
    {
        if (string.Equals(language?.Trim(), "en", StringComparison.OrdinalIgnoreCase))
        {
            return "en";
        }

        if (string.Equals(language?.Trim(), "vi", StringComparison.OrdinalIgnoreCase))
        {
            return "vi";
        }

        throw new ArgumentException("Language must be 'vi' or 'en'.", paramName);
    }
}
