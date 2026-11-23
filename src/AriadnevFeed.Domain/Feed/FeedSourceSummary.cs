namespace AriadnevFeed.Domain.Feed;

public sealed class FeedSourceSummary
{
    public const int MaxKeyLength = 100;
    public const int MaxNameLength = 200;
    public const int MaxUrlLength = 2048;

    private FeedSourceSummary(
        Guid id,
        string key,
        string name,
        Uri siteUrl,
        DateTimeOffset updatedAt)
    {
        Id = id;
        Key = key;
        Name = name;
        SiteUrl = siteUrl;
        UpdatedAt = updatedAt;
    }

    public Guid Id { get; }
    public string Key { get; private set; }
    public string Name { get; private set; }
    public Uri SiteUrl { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public static FeedSourceSummary Create(
        Guid id,
        string key,
        string name,
        Uri siteUrl,
        DateTimeOffset updatedAt)
    {
        ValidateId(id, nameof(id));
        return new FeedSourceSummary(
            id,
            ValidateText(key, MaxKeyLength, nameof(key)),
            ValidateText(name, MaxNameLength, nameof(name)),
            ValidateHttpUri(siteUrl, nameof(siteUrl)),
            updatedAt.ToUniversalTime());
    }

    public static FeedSourceSummary Reconstitute(
        Guid id,
        string key,
        string name,
        Uri siteUrl,
        DateTimeOffset updatedAt) =>
        Create(id, key, name, siteUrl, updatedAt);

    public bool Update(string key, string name, Uri siteUrl, DateTimeOffset updatedAt)
    {
        var validatedKey = ValidateText(key, MaxKeyLength, nameof(key));
        var validatedName = ValidateText(name, MaxNameLength, nameof(name));
        var validatedSiteUrl = ValidateHttpUri(siteUrl, nameof(siteUrl));
        var updatedUtc = updatedAt.ToUniversalTime();

        if (updatedUtc < UpdatedAt)
        {
            return false;
        }

        Key = validatedKey;
        Name = validatedName;
        SiteUrl = validatedSiteUrl;
        UpdatedAt = updatedUtc;
        return true;
    }

    private static void ValidateId(Guid id, string paramName)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("Source identifier cannot be empty.", paramName);
        }
    }

    private static string ValidateText(string value, int maxLength, string paramName)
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

    private static Uri ValidateHttpUri(Uri url, string paramName)
    {
        ArgumentNullException.ThrowIfNull(url, paramName);
        if (!url.IsAbsoluteUri ||
            (!string.Equals(url.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(url.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) ||
            string.IsNullOrWhiteSpace(url.Host) ||
            url.AbsoluteUri.Length > MaxUrlLength)
        {
            throw new ArgumentException("Site URL must be an absolute HTTP or HTTPS URI.", paramName);
        }

        return url;
    }
}
