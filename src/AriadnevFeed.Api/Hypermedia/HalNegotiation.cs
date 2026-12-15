using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

namespace AriadnevFeed.Api.Hypermedia;

public static class HalNegotiation
{
    public const string HalForms = "application/prs.hal-forms+json";
    public const string Hal = "application/hal+json";

    private static readonly MediaTypeHeaderValue HalFormsMediaType = MediaTypeHeaderValue.Parse(HalForms);
    private static readonly MediaTypeHeaderValue HalMediaType = MediaTypeHeaderValue.Parse(Hal);
    private static readonly HalRepresentation HalFormsRepresentation = new(HalForms, IncludeTemplates: true);
    private static readonly HalRepresentation HalOnlyRepresentation = new(Hal, IncludeTemplates: false);

    public static bool TryNegotiate(
        HttpContext context,
        out HalRepresentation representation,
        [NotNullWhen(false)] out IResult? error)
    {
        ArgumentNullException.ThrowIfNull(context);

        AppendVary(context.Response, HeaderNames.Accept);

        if (!TryParseAcceptHeader(context.Request.Headers.Accept, out var accepted))
        {
            representation = default;
            error = Problems.BadRequest(
                "Invalid Accept header",
                "The Accept header could not be parsed as a valid media range list.");
            return false;
        }

        var formsQuality = Quality(accepted, HalFormsMediaType);
        var halQuality = Quality(accepted, HalMediaType);
        if (formsQuality == 0 && halQuality == 0)
        {
            representation = default;
            error = Problems.NotAcceptable(
                "No supported representation",
                $"Supported media types are {HalForms} and {Hal}.");
            return false;
        }

        representation = formsQuality >= halQuality ? HalFormsRepresentation : HalOnlyRepresentation;
        error = null;
        return true;
    }

    public static void AppendVary(HttpResponse response, string headerName)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentException.ThrowIfNullOrWhiteSpace(headerName);

        foreach (var existingValue in response.Headers.Vary)
        {
            if (existingValue is null)
            {
                continue;
            }

            foreach (var part in existingValue.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (string.Equals(part, headerName, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }
        }

        response.Headers.Append(HeaderNames.Vary, headerName);
    }

    /// <summary>Parses an Accept header into media ranges; false when any range or its quality is malformed.</summary>
    internal static bool TryParseAcceptHeader(StringValues rawAccept, out List<MediaTypeHeaderValue> accepted)
    {
        accepted = [];
        if (StringValues.IsNullOrEmpty(rawAccept))
        {
            return true;
        }

        foreach (var headerLine in rawAccept)
        {
            if (string.IsNullOrWhiteSpace(headerLine))
            {
                continue;
            }

            if (!TrySplitMediaRanges(headerLine, out var segments))
            {
                return false;
            }

            foreach (var segment in segments)
            {
                var trimmed = segment.Trim();
                if (trimmed.Length == 0)
                {
                    continue;
                }

                if (!MediaTypeHeaderValue.TryParse(trimmed, out var mediaType) || !HasValidQuality(mediaType))
                {
                    return false;
                }

                accepted.Add(mediaType);
            }
        }

        return true;
    }

    private static bool TrySplitMediaRanges(string value, out List<string> segments)
    {
        segments = [];
        var start = 0;
        var inQuotes = false;
        var escaped = false;

        for (var index = 0; index < value.Length; index++)
        {
            var current = value[index];
            if (escaped)
            {
                escaped = false;
                continue;
            }

            if (inQuotes && current == '\\')
            {
                escaped = true;
                continue;
            }

            if (current == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }

            if (!inQuotes && current == ',')
            {
                segments.Add(value[start..index]);
                start = index + 1;
            }
        }

        if (inQuotes || escaped)
        {
            return false;
        }

        segments.Add(value[start..]);
        return true;
    }

    private static bool HasValidQuality(MediaTypeHeaderValue mediaType)
    {
        var qualityParameterCount = 0;
        foreach (var parameter in mediaType.Parameters)
        {
            if (parameter.Name.Equals("q", StringComparison.OrdinalIgnoreCase))
            {
                qualityParameterCount++;
            }
        }

        return qualityParameterCount == 0 || (qualityParameterCount == 1 && mediaType.Quality.HasValue);
    }

    /// <summary>The quality the most specific matching range gives <paramref name="candidate"/>; 1 when none is listed.</summary>
    internal static double Quality(List<MediaTypeHeaderValue> accepted, MediaTypeHeaderValue candidate)
    {
        if (accepted.Count == 0)
        {
            return 1;
        }

        return accepted.Where(candidate.IsSubsetOf)
            .OrderBy(static range => range.MatchesAllTypes)
            .ThenBy(static range => range.MatchesAllSubTypes)
            .ThenByDescending(static range => CountMediaParameters(range))
            .ThenByDescending(static range => range.Quality ?? 1)
            .Select(static range => range.Quality ?? 1)
            .FirstOrDefault();
    }

    private static int CountMediaParameters(MediaTypeHeaderValue range)
    {
        var count = 0;
        foreach (var parameter in range.Parameters)
        {
            if (!parameter.Name.Equals("q", StringComparison.OrdinalIgnoreCase))
            {
                count++;
            }
        }

        return count;
    }
}
