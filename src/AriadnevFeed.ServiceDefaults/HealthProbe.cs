using System.Globalization;
using System.Net;

namespace AriadnevFeed.ServiceDefaults;

public static class HealthProbe
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);

    public static bool TryValidateUrl(string? rawUrl, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return false;
        }

        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var parsed) ||
            !string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(parsed.UserInfo) ||
            !string.IsNullOrEmpty(parsed.Fragment))
        {
            return false;
        }

        if (!string.Equals(parsed.Host, "localhost", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(parsed.Host, "127.0.0.1", StringComparison.Ordinal))
        {
            return false;
        }

        // Require an explicit port in the raw authority so default port omission is rejected.
        var schemeDelimiter = rawUrl.IndexOf("://", StringComparison.Ordinal);
        if (schemeDelimiter < 0)
        {
            return false;
        }

        var authorityStart = schemeDelimiter + 3;
        var pathStart = rawUrl.IndexOfAny(['/', '?', '#'], authorityStart);
        var authority = pathStart >= 0 ? rawUrl[authorityStart..pathStart] : rawUrl[authorityStart..];
        var colonIndex = authority.LastIndexOf(':');
        if (colonIndex <= 0 || colonIndex == authority.Length - 1)
        {
            return false;
        }

        if (!int.TryParse(authority[(colonIndex + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
            port is < 1 or > 65535)
        {
            return false;
        }

        uri = parsed;
        return true;
    }

    public static async Task<int> RunAsync(
        string[] args,
        HttpMessageHandler? messageHandler = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);

        if (args.Length != 2 ||
            !string.Equals(args[0], "--health-probe", StringComparison.Ordinal) ||
            !TryValidateUrl(args[1], out var targetUri) ||
            targetUri is null)
        {
            return 2;
        }

        var ownsHandler = messageHandler is null;
        var handler = messageHandler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
        };

        try
        {
            using var client = new HttpClient(handler, disposeHandler: ownsHandler)
            {
                Timeout = ProbeTimeout,
            };
            using var request = new HttpRequestMessage(HttpMethod.Get, targetUri);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            return response.StatusCode == HttpStatusCode.OK ? 0 : 1;
        }
        catch (HttpRequestException)
        {
            return 1;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return 1;
        }
    }
}
