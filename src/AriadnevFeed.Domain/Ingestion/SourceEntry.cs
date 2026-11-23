using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace AriadnevFeed.Domain.Ingestion;

public sealed record SourceEntry
{
    public const int MaxTitleLength = FeedEntryLimits.MaxTitleLength;
    public const int MaxExcerptLength = FeedEntryLimits.MaxExcerptLength;
    public const int MaxOriginalUrlLength = FeedEntryLimits.MaxOriginalUrlLength;
    public const int MaxExternalIdLength = FeedEntryLimits.MaxExternalIdLength;

    public static readonly TimeSpan MaxFutureClockSkew = TimeSpan.FromHours(1);

    private const char Ellipsis = '\u2026';

    private SourceEntry(
        string externalId,
        string title,
        Uri originalUrl,
        string? excerpt,
        string language,
        DateTimeOffset? publishedAt,
        string contentHash)
    {
        ExternalId = externalId;
        Title = title;
        OriginalUrl = originalUrl;
        Excerpt = excerpt;
        Language = language;
        PublishedAt = publishedAt;
        ContentHash = contentHash;
    }

    public string ExternalId { get; }
    public string Title { get; }
    public Uri OriginalUrl { get; }
    public string? Excerpt { get; }
    public string Language { get; }
    public DateTimeOffset? PublishedAt { get; }
    public string ContentHash { get; }

    public static bool TryCreate(
        string? rawExternalId,
        string? rawTitle,
        string? rawOriginalUrl,
        string? rawExcerptPlainText,
        string? rawItemLanguage,
        string sourceLanguage,
        DateTimeOffset? rawPublishedAt,
        DateTimeOffset now,
        bool excerptPermitted,
        int excerptMaxLength,
        out SourceEntry? entry)
    {
        entry = null;

        var normalizedTitle = NormalizeWhitespace(rawTitle);
        if (string.IsNullOrEmpty(normalizedTitle))
        {
            return false;
        }

        if (normalizedTitle.Length > MaxTitleLength)
        {
            normalizedTitle = TruncateAtWordBoundary(normalizedTitle, MaxTitleLength);
        }

        if (!TryParseHttpUri(rawOriginalUrl, out var originalUrl))
        {
            return false;
        }

        var normalizedSourceLanguage = FeedLanguages.RequireConfigured(sourceLanguage, nameof(sourceLanguage));
        var language = FeedLanguages.TryNormalizeItem(rawItemLanguage, out var itemLanguage)
            ? itemLanguage
            : normalizedSourceLanguage;

        var publishedAt = NormalizePublishedAt(rawPublishedAt, now);

        string? excerpt = null;
        if (excerptPermitted && excerptMaxLength > 0)
        {
            var normalizedExcerpt = NormalizeWhitespace(rawExcerptPlainText);
            if (!string.IsNullOrEmpty(normalizedExcerpt))
            {
                var limit = Math.Min(excerptMaxLength, MaxExcerptLength);
                excerpt = TruncateAtWordBoundary(normalizedExcerpt, limit);
            }
        }

        var externalId = ResolveExternalId(rawExternalId, originalUrl, normalizedTitle, publishedAt);
        var contentHash = ComputeContentHash(normalizedTitle, originalUrl, excerpt, publishedAt);

        entry = new SourceEntry(
            externalId,
            normalizedTitle,
            originalUrl,
            excerpt,
            language,
            publishedAt,
            contentHash);
        return true;
    }

    public static string ResolveExternalId(
        string? rawExternalId,
        Uri? originalUrl,
        string normalizedTitle,
        DateTimeOffset? publishedAt)
    {
        if (!string.IsNullOrWhiteSpace(rawExternalId))
        {
            return BoundExternalId(rawExternalId.Trim());
        }

        if (originalUrl is not null)
        {
            return BoundExternalId(originalUrl.AbsoluteUri);
        }

        var titlePart = NormalizeWhitespace(normalizedTitle);
        var publishedPart = publishedAt?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) ?? string.Empty;
        return HashSha256Hex($"{titlePart}\n{publishedPart}");
    }

    public static DateTimeOffset? NormalizePublishedAt(DateTimeOffset? rawPublishedAt, DateTimeOffset now)
    {
        if (rawPublishedAt is null || rawPublishedAt.Value == DateTimeOffset.MinValue)
        {
            return null;
        }

        var publishedUtc = rawPublishedAt.Value.ToUniversalTime();
        var maxAllowed = now.ToUniversalTime() + MaxFutureClockSkew;
        return publishedUtc > maxAllowed ? null : publishedUtc;
    }

    public static string ComputeContentHash(
        string normalizedTitle,
        Uri originalUrl,
        string? normalizedExcerpt,
        DateTimeOffset? publishedAt)
    {
        ArgumentNullException.ThrowIfNull(originalUrl);
        var titlePart = NormalizeWhitespace(normalizedTitle);
        var excerptPart = normalizedExcerpt is null ? string.Empty : NormalizeWhitespace(normalizedExcerpt);
        var publishedPart = publishedAt?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) ?? string.Empty;
        return HashSha256Hex($"{titlePart}\n{originalUrl.AbsoluteUri}\n{excerptPart}\n{publishedPart}");
    }

    public static string NormalizeWhitespace(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length);
        var inWhitespace = true;

        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!inWhitespace)
                {
                    builder.Append(' ');
                    inWhitespace = true;
                }
            }
            else
            {
                builder.Append(ch);
                inWhitespace = false;
            }
        }

        if (builder.Length > 0 && builder[^1] == ' ')
        {
            builder.Length--;
        }

        return builder.ToString();
    }

    public static string TruncateAtWordBoundary(string normalizedText, int maxLength)
    {
        ArgumentNullException.ThrowIfNull(normalizedText);
        if (maxLength <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxLength), "Maximum length must be positive.");
        }

        if (normalizedText.Length <= maxLength)
        {
            return normalizedText;
        }

        if (maxLength == 1)
        {
            return Ellipsis.ToString();
        }

        var budget = maxLength - 1;
        if (normalizedText[budget] == ' ')
        {
            var exactBoundary = normalizedText[..budget].TrimEnd();
            if (exactBoundary.Length > 0)
            {
                return exactBoundary + Ellipsis;
            }
        }

        var lastSpace = normalizedText.LastIndexOf(' ', budget - 1);
        if (lastSpace > 0)
        {
            var wordPrefix = normalizedText[..lastSpace].TrimEnd();
            if (wordPrefix.Length > 0)
            {
                return wordPrefix + Ellipsis;
            }
        }

        return normalizedText[..budget] + Ellipsis;
    }

    private static bool TryParseHttpUri(string? rawUrl, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return false;
        }

        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var candidate))
        {
            return false;
        }

        if ((!string.Equals(candidate.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(candidate.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) ||
            string.IsNullOrWhiteSpace(candidate.Host) ||
            candidate.AbsoluteUri.Length > MaxOriginalUrlLength)
        {
            return false;
        }

        uri = candidate;
        return true;
    }

    private static string BoundExternalId(string candidate) =>
        candidate.Length > MaxExternalIdLength
            ? FeedEntryLimits.HashedExternalIdPrefix + HashSha256Hex(candidate)
            : candidate;

    private static string HashSha256Hex(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexStringLower(bytes);
    }
}
