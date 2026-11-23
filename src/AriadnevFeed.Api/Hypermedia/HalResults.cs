using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

namespace AriadnevFeed.Api.Hypermedia;

public static class HalResults
{
    private static readonly byte[] ETagSeparator = [0];
    private static readonly JsonSerializerOptions HalFormsOptions = CreateOptions(includeTemplates: true);
    private static readonly JsonSerializerOptions HalOptions = CreateOptions(includeTemplates: false);

    public static IResult Ok<TResource>(HttpContext context, TResource resource, CachePolicy cachePolicy)
        where TResource : IHalResource
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(resource);

        if (!HalNegotiation.TryNegotiate(context, out var representation, out var error))
        {
            return error;
        }

        return Ok(context, resource, cachePolicy, representation);
    }

    public static IResult Ok<TResource>(
        HttpContext context,
        TResource resource,
        CachePolicy cachePolicy,
        HalRepresentation representation)
        where TResource : IHalResource
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentException.ThrowIfNullOrWhiteSpace(representation.MediaType, nameof(representation));

        HalNegotiation.AppendVary(context.Response, HeaderNames.Accept);

        var options = representation.IncludeTemplates ? HalFormsOptions : HalOptions;
        var payload = JsonSerializer.SerializeToUtf8Bytes(resource, resource.GetType(), options);

        EntityTagHeaderValue? etag = null;
        if (cachePolicy.IsPublic)
        {
            etag = ComputeStrongETag(representation.MediaType, payload);
            if (CanReturnNotModified(context.Request.Method) &&
                MatchesIfNoneMatch(context.Request.Headers.IfNoneMatch, etag))
            {
                return new HalResponseResult(
                    StatusCodes.Status304NotModified,
                    representation.MediaType,
                    cachePolicy.HeaderValue,
                    etag.ToString(),
                    payload: null);
            }
        }

        return new HalResponseResult(
            StatusCodes.Status200OK,
            representation.MediaType,
            cachePolicy.HeaderValue,
            etag?.ToString(),
            payload);
    }

    private static EntityTagHeaderValue ComputeStrongETag(string mediaType, ReadOnlySpan<byte> payload)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData(Encoding.UTF8.GetBytes(mediaType));
        hasher.AppendData(ETagSeparator);
        hasher.AppendData(payload);
        hasher.GetHashAndReset(hash);
        return new EntityTagHeaderValue($"\"{Base64Url.EncodeToString(hash)}\"", isWeak: false);
    }

    private static bool CanReturnNotModified(string method) =>
        string.IsNullOrEmpty(method) || HttpMethods.IsGet(method) || HttpMethods.IsHead(method);

    private static bool MatchesIfNoneMatch(StringValues headerValues, EntityTagHeaderValue currentETag)
    {
        if (StringValues.IsNullOrEmpty(headerValues))
        {
            return false;
        }

        if (!EntityTagHeaderValue.TryParseList(headerValues, out var candidates))
        {
            return false;
        }

        foreach (var candidate in candidates)
        {
            if (candidate.Equals(EntityTagHeaderValue.Any) || currentETag.Compare(candidate, useStrongComparison: false))
            {
                return true;
            }
        }

        return false;
    }

    private static JsonSerializerOptions CreateOptions(bool includeTemplates)
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            Converters = { new ResourceConverter(includeTemplates) },
        };
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }

    private sealed class HalResponseResult(
        int statusCode,
        string contentType,
        string cacheControl,
        string? etag,
        byte[]? payload) : IResult, IStatusCodeHttpResult, IContentTypeHttpResult
    {
        public int? StatusCode => statusCode;

        public string? ContentType => payload is null ? null : contentType;

        public async Task ExecuteAsync(HttpContext httpContext)
        {
            ArgumentNullException.ThrowIfNull(httpContext);

            var response = httpContext.Response;
            response.StatusCode = statusCode;
            response.Headers.CacheControl = cacheControl;
            if (etag is not null)
            {
                response.Headers.ETag = etag;
            }

            if (payload is null)
            {
                return;
            }

            response.ContentType = contentType;
            response.ContentLength = payload.Length;
            await response.Body.WriteAsync(payload, httpContext.RequestAborted).ConfigureAwait(false);
        }
    }
}
