namespace AriadnevFeed.Domain.Ingestion;

public static class FeedLanguages
{
    public const string English = "en";
    public const string Vietnamese = "vi";

    public static bool TryNormalizeConfigured(string? raw, out string normalized)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            normalized = string.Empty;
            return false;
        }

        var trimmed = raw.Trim();
        if (string.Equals(trimmed, English, StringComparison.OrdinalIgnoreCase))
        {
            normalized = English;
            return true;
        }

        if (string.Equals(trimmed, Vietnamese, StringComparison.OrdinalIgnoreCase))
        {
            normalized = Vietnamese;
            return true;
        }

        normalized = string.Empty;
        return false;
    }

    public static bool TryNormalizeItem(string? raw, out string normalized)
    {
        if (TryNormalizeConfigured(raw, out normalized))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        if (trimmed.StartsWith("en-", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("en_", StringComparison.OrdinalIgnoreCase))
        {
            normalized = English;
            return true;
        }

        if (trimmed.StartsWith("vi-", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("vi_", StringComparison.OrdinalIgnoreCase))
        {
            normalized = Vietnamese;
            return true;
        }

        return false;
    }

    public static string RequireConfigured(string? raw, string paramName)
    {
        if (!TryNormalizeConfigured(raw, out var normalized))
        {
            throw new ArgumentException("Language must be 'vi' or 'en'.", paramName);
        }

        return normalized;
    }
}
