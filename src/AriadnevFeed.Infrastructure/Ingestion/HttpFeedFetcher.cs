using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using AriadnevFeed.Application.Ingestion;
using AriadnevFeed.Domain.Ingestion;
using Microsoft.Extensions.Options;

namespace AriadnevFeed.Infrastructure.Ingestion;

internal sealed class HttpFeedFetcher(HttpClient httpClient, IOptions<IngestionOptions> options) : IFeedFetcher
{
    private const int ReadBufferSize = 16 * 1024;

    private static readonly string[] AcceptedMediaTypes =
    [
        "application/rss+xml",
        "application/atom+xml",
        "application/xml",
        "text/xml",
    ];

    public static string BuildUserAgent()
    {
        var version = typeof(HttpFeedFetcher).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        return $"AriadnevFeed/{version} (+https://feed.ariadnev.com)";
    }

    public static void ConfigureClientHeaders(HttpClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        client.DefaultRequestHeaders.UserAgent.Clear();
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", BuildUserAgent());
        client.DefaultRequestHeaders.Accept.Clear();
        foreach (var mediaType in AcceptedMediaTypes)
        {
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue(mediaType));
        }
    }

    public async Task<FeedFetchResult> FetchAsync(FeedSource source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);

        var settings = options.Value;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(settings.FetchTimeout);

        try
        {
            return await ExecuteFetchLoopAsync(source, settings, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (ContainsBlockedAddressException(exception))
        {
            return FeedFetchResult.Failed(FetchFailureKind.BlockedAddress);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return FeedFetchResult.Failed(FetchFailureKind.Timeout);
        }
        catch (HttpRequestException exception) when (exception.InnerException is TimeoutException)
        {
            return FeedFetchResult.Failed(FetchFailureKind.Timeout);
        }
        catch (HttpRequestException exception) when (exception.StatusCode is not null)
        {
            return FeedFetchResult.Failed(FetchFailureKind.HttpStatus);
        }
        catch (HttpRequestException) when (!cancellationToken.IsCancellationRequested)
        {
            return FeedFetchResult.Failed(FetchFailureKind.Transport);
        }
        catch (SocketException) when (!cancellationToken.IsCancellationRequested)
        {
            return FeedFetchResult.Failed(FetchFailureKind.Transport);
        }
        catch (IOException) when (!cancellationToken.IsCancellationRequested)
        {
            return FeedFetchResult.Failed(FetchFailureKind.Transport);
        }
        catch (InvalidDataException)
        {
            return FeedFetchResult.Failed(FetchFailureKind.Transport);
        }
    }

    private async Task<FeedFetchResult> ExecuteFetchLoopAsync(
        FeedSource source,
        IngestionOptions settings,
        CancellationToken requestToken)
    {
        var currentUri = source.FeedUrl;

        for (var redirectCount = 0; ; redirectCount++)
        {
            if (!IsAllowedScheme(currentUri))
            {
                return FeedFetchResult.Failed(FetchFailureKind.BlockedAddress);
            }

            var sendValidators = redirectCount == 0 || IsSameOrigin(currentUri, source.FeedUrl);
            using var request = CreateRequest(currentUri, source, sendValidators);
            using var response = await httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, requestToken)
                .ConfigureAwait(false);

            if (IsRedirect(response.StatusCode))
            {
                var next = ResolveRedirect(currentUri, response, redirectCount, settings.MaxRedirects);
                if (next.Failure is { } redirectFailure)
                {
                    return FeedFetchResult.Failed(redirectFailure);
                }

                currentUri = next.NextUri!;
                continue;
            }

            return await HandleFinalResponseAsync(response, settings.MaxResponseBytes, requestToken)
                .ConfigureAwait(false);
        }
    }

    private static (Uri? NextUri, FetchFailureKind? Failure) ResolveRedirect(
        Uri currentUri,
        HttpResponseMessage response,
        int redirectCount,
        int maxRedirects)
    {
        if (redirectCount >= maxRedirects)
        {
            return (null, FetchFailureKind.HttpStatus);
        }

        var location = response.Headers.Location;
        if (location is null || !Uri.TryCreate(currentUri, location, out var nextUri))
        {
            return (null, FetchFailureKind.HttpStatus);
        }

        return IsAllowedScheme(nextUri)
            ? (nextUri, null)
            : (null, FetchFailureKind.BlockedAddress);
    }

    private static async Task<FeedFetchResult> HandleFinalResponseAsync(
        HttpResponseMessage response,
        long maxResponseBytes,
        CancellationToken requestToken)
    {
        var etag = response.Headers.ETag?.ToString();
        var lastModified = response.Content.Headers.LastModified;

        if (response.StatusCode == HttpStatusCode.NotModified)
        {
            return FeedFetchResult.NotModified(etag, lastModified);
        }

        if (!response.IsSuccessStatusCode)
        {
            return FeedFetchResult.Failed(FetchFailureKind.HttpStatus);
        }

        if (response.Content.Headers.ContentLength is { } contentLength &&
            contentLength > maxResponseBytes)
        {
            return FeedFetchResult.Failed(FetchFailureKind.TooLarge);
        }

        var body = await ReadBoundedDecompressedBodyAsync(response.Content, maxResponseBytes, requestToken)
            .ConfigureAwait(false);
        return body is null
            ? FeedFetchResult.Failed(FetchFailureKind.TooLarge)
            : FeedFetchResult.Updated(body, etag, lastModified);
    }

    private static HttpRequestMessage CreateRequest(Uri uri, FeedSource source, bool sendValidators)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (sendValidators)
        {
            if (!string.IsNullOrWhiteSpace(source.ETag))
            {
                request.Headers.TryAddWithoutValidation("If-None-Match", source.ETag);
            }

            if (source.LastModified is { } lastModified)
            {
                request.Headers.TryAddWithoutValidation(
                    "If-Modified-Since",
                    lastModified.ToUniversalTime().ToString("R", CultureInfo.InvariantCulture));
            }
        }

        return request;
    }

    private static async Task<MemoryStream?> ReadBoundedDecompressedBodyAsync(
        HttpContent content,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        var responseStream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (responseStream.ConfigureAwait(false))
        {
            var output = new MemoryStream();
            var buffer = new byte[ReadBufferSize];
            long totalRead = 0;

            try
            {
                while (true)
                {
                    var bytesRead = await responseStream
                        .ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)
                        .ConfigureAwait(false);
                    if (bytesRead == 0)
                    {
                        break;
                    }

                    totalRead += bytesRead;
                    if (totalRead > maxBytes)
                    {
                        await output.DisposeAsync().ConfigureAwait(false);
                        return null;
                    }

                    await output.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken).ConfigureAwait(false);
                }

                output.Position = 0;
                return output;
            }
            catch
            {
                await output.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
    }

    private static bool IsRedirect(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static bool IsAllowedScheme(Uri uri) =>
        uri.IsAbsoluteUri &&
        (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
         string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) &&
        !string.IsNullOrWhiteSpace(uri.Host);

    private static bool IsSameOrigin(Uri left, Uri right) =>
        Uri.Compare(left, right, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;

    private static bool ContainsBlockedAddressException(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is BlockedFeedAddressException)
            {
                return true;
            }
        }

        return false;
    }
}
