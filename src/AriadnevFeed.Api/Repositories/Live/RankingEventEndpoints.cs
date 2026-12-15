using System.Globalization;
using System.Threading.Channels;
using AriadnevFeed.Api.Hypermedia;
using AriadnevFeed.Api.Identity;
using AriadnevFeed.Application.Repositories;
using AriadnevFeed.Application.Repositories.Queries;
using AriadnevFeed.Infrastructure.Repositories;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Microsoft.OpenApi;

namespace AriadnevFeed.Api.Repositories.Live;

/// <summary>
/// <c>GET /v1/rankings/events</c>: a <c>text/event-stream</c> of ranking publication notices. The framing is written
/// here rather than through the framework's server-sent events result, which cannot write the heartbeat comments
/// that keep the stream open through proxies.
/// </summary>
public static class RankingEventEndpoints
{
    internal const string RouteName = "getRankingEvents";
    internal const string RoutePattern = "/rankings/events";

    /// <summary>Seconds a client refused for lack of a free stream waits before it tries again.</summary>
    public const int RetryAfterSeconds = 30;

    private const string LastEventIdHeader = "Last-Event-ID";

    /// <summary>The longest a new stream waits for the first read of the publications before it answers 503.</summary>
    private static readonly TimeSpan MaxSnapshotWait = TimeSpan.FromSeconds(10);

    private const string FormatDescription =
        "A server-sent events stream. It opens with `retry: 10000`. Each event is `id: <asOf>`, " +
        "`event: rankings-published` and one `data:` line of JSON: " +
        "`{\"asOf\":\"YYYY-MM-DD\",\"periods\":[\"day\",\"week\",\"month\"],\"publishedAt\":\"<RFC 3339 time>\"}`. " +
        "An event is a notice only; refetch the rankings it names. A `: keep-alive` comment is sent every 20 " +
        "seconds, and the stream completes after 13.5 to 15 minutes, a random share shorter so streams do not all end " +
        "together. When it replays nothing, the opening frame also carries `id:` with the newest publication date, " +
        "so a client that never received an event still reconnects with `Last-Event-ID`. Reconnect with " +
        "`Last-Event-ID` set to the last event ID to receive the publications missed since, at most the last 7; " +
        "an ID that is not a date is ignored.";

    private static readonly MediaTypeHeaderValue EventStream = new(RankingEventFormat.MediaType);

    public static IServiceCollection AddRankingEvents(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddRepositoriesLiveOptions(configuration);
        services.AddSingleton<RankingEventHub>();

        // The build generates the OpenAPI document by starting the host without a database.
        if (!IdentityServiceExtensions.IsOpenApiDocumentGeneration())
        {
            services.AddHostedService<RankingPublicationWatcher>();
        }

        return services;
    }

    public static RouteGroupBuilder MapRankingEventEndpoints(this RouteGroupBuilder group)
    {
        ArgumentNullException.ThrowIfNull(group);

        group.MapGet(RoutePattern, StreamAsync)
            .WithName(RouteName)
            .WithSummary("Stream ranking publications")
            .WithDescription(
                "Notifies the client each time new rankings are published, about once a day. " + FormatDescription)
            .Produces<string>(StatusCodes.Status200OK, RankingEventFormat.MediaType)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status406NotAcceptable)
            .ProducesProblem(StatusCodes.Status500InternalServerError)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .AddOpenApiOperationTransformer(DescribeOperationAsync);

        return group;
    }

    private static async Task<IResult> StreamAsync(
        HttpContext context,
        RankingEventHub hub,
        IHostApplicationLifetime lifetime,
        IOptions<RepositoryLiveOptions> options,
        TimeProvider clock)
    {
        HalNegotiation.AppendVary(context.Response, HeaderNames.Accept);
        if (!HalNegotiation.TryParseAcceptHeader(context.Request.Headers.Accept, out var accepted))
        {
            return Problems.BadRequest(
                "Invalid Accept header",
                "The Accept header could not be parsed as a valid media range list.");
        }

        if (HalNegotiation.Quality(accepted, EventStream) == 0)
        {
            return Problems.NotAcceptable(detail: $"This resource is available only as {RankingEventFormat.MediaType}.");
        }

        if (!hub.TryOpen(out var queue))
        {
            return Unavailable(context, "This instance holds its maximum number of ranking streams. Try again later.");
        }

        try
        {
            var settings = options.Value;
            using var expiry = new CancellationTokenSource(
                RankingEventFormat.Lifetime(settings.MaxLifetime, Random.Shared.NextDouble(), settings.HeartbeatInterval),
                clock);
            using var stream = CancellationTokenSource.CreateLinkedTokenSource(
                context.RequestAborted,
                lifetime.ApplicationStopping,
                expiry.Token);

            // The queue is open before the publications are read, so one that arrives in between is not missed; the
            // comparison with what the client already has drops it if the read saw it too. The read is from memory:
            // a stream never holds a database connection.
            // They are normally read while the host starts. If that read failed, a stream waits at most one poll
            // (and never more than ten seconds) for the next, then answers at once rather than staying silent.
            using var snapshotDeadline = new CancellationTokenSource(
                settings.PollInterval < MaxSnapshotWait ? settings.PollInterval : MaxSnapshotWait,
                clock);
            using var snapshotWait = CancellationTokenSource.CreateLinkedTokenSource(stream.Token, snapshotDeadline.Token);
            IReadOnlyList<RankingPublicationRow> recent;
            try
            {
                recent = await hub.ReadRecentAsync(snapshotWait.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (snapshotWait.Token.IsCancellationRequested)
            {
                return context.RequestAborted.IsCancellationRequested
                    ? Results.Empty
                    : Unavailable(context, "The ranking publications are not loaded yet. Try again later.");
            }

            await WriteStreamAsync(context, queue, recent, ReadLastEventId(context.Request), settings, clock, stream.Token)
                .ConfigureAwait(false);
            return Results.Empty;
        }
        finally
        {
            hub.Close(queue);
        }
    }

    private static ProblemHttpResult Unavailable(HttpContext context, string detail)
    {
        context.Response.Headers.RetryAfter = RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
        return TypedResults.Problem(
            detail: detail,
            statusCode: StatusCodes.Status503ServiceUnavailable,
            title: "No ranking stream available",
            type: Problems.DefaultType);
    }

    private static DateOnly? ReadLastEventId(HttpRequest request) =>
        request.Headers.TryGetValue(LastEventIdHeader, out var header) &&
        header.Count == 1 &&
        RankingEventFormat.TryParseLastEventId(header[0], out var parsed)
            ? parsed
            : null;

    private static async Task WriteStreamAsync(
        HttpContext context,
        ChannelReader<RankingPublicationRow> queue,
        IReadOnlyList<RankingPublicationRow> recent,
        DateOnly? lastSeen,
        RepositoryLiveOptions options,
        TimeProvider clock,
        CancellationToken token)
    {
        var response = context.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = RankingEventFormat.MediaType;
        response.Headers.CacheControl = "no-store";
        context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

        var known = recent.Count > 0 ? recent[0].AsOf : (DateOnly?)null;
        var replay = RankingEventFormat.Replay(recent, lastSeen);
        using var heartbeat = new PeriodicTimer(options.HeartbeatInterval, clock);
        try
        {
            // With a replay the last replayed event carries the newest ID; announcing it first would let a client
            // that drops mid-replay skip the rest.
            await response.WriteAsync(RankingEventFormat.Opening(replay.Count == 0 ? known : null), token)
                .ConfigureAwait(false);
            foreach (var publication in replay)
            {
                await WriteEventAsync(response, publication, token).ConfigureAwait(false);
            }

            await response.Body.FlushAsync(token).ConfigureAwait(false);
            await ForwardAsync(response, queue, heartbeat, known, token).ConfigureAwait(false);
        }
        catch (Exception exception) when (
            exception is OperationCanceledException or IOException &&
            (token.IsCancellationRequested || context.RequestAborted.IsCancellationRequested))
        {
            // The client left, the lifetime ran out or the host is stopping: the stream simply completes.
        }
    }

    /// <summary>Writes each new notice and a heartbeat on every tick until the queue completes or the token fires.</summary>
    private static async Task ForwardAsync(
        HttpResponse response,
        ChannelReader<RankingPublicationRow> queue,
        PeriodicTimer heartbeat,
        DateOnly? known,
        CancellationToken token)
    {
        Task<bool>? notice = null;
        Task<bool>? tick = null;
        while (true)
        {
            notice ??= queue.WaitToReadAsync(token).AsTask();
            tick ??= heartbeat.WaitForNextTickAsync(token).AsTask();
            var ready = await Task.WhenAny(notice, tick).ConfigureAwait(false);
            if (token.IsCancellationRequested)
            {
                return;
            }

            if (ready == notice)
            {
                if (!await notice.ConfigureAwait(false))
                {
                    return;
                }

                notice = null;
                while (queue.TryRead(out var publication))
                {
                    if (known is null || publication.AsOf > known)
                    {
                        known = publication.AsOf;
                        await WriteEventAsync(response, publication, token).ConfigureAwait(false);
                    }
                }
            }
            else
            {
                if (!await tick.ConfigureAwait(false))
                {
                    return;
                }

                tick = null;
                await response.WriteAsync(RankingEventFormat.Heartbeat, token).ConfigureAwait(false);
            }

            await response.Body.FlushAsync(token).ConfigureAwait(false);
        }
    }

    private static async Task WriteEventAsync(
        HttpResponse response,
        RankingPublicationRow publication,
        CancellationToken cancellationToken)
    {
        await response.WriteAsync(RankingEventFormat.Event(publication), cancellationToken).ConfigureAwait(false);
        RepositoriesTelemetry.LiveEventsSent.Add(1);
    }

    private static Task DescribeOperationAsync(
        OpenApiOperation operation,
        Microsoft.AspNetCore.OpenApi.OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken)
    {
        operation.Parameters ??= [];
        operation.Parameters.Add(new OpenApiParameter
        {
            Name = LastEventIdHeader,
            In = ParameterLocation.Header,
            Required = false,
            Description =
                "The ID of the last event the client received, which an EventSource sends on reconnect. The " +
                "publications after it are replayed, at most the last 7; a value that is not a date is ignored.",
            Schema = new OpenApiSchema { Type = JsonSchemaType.String, Format = "date" },
        });

        if (operation.Responses is null)
        {
            return Task.CompletedTask;
        }

        if (operation.Responses.TryGetValue("200", out var okResponse) && okResponse is OpenApiResponse ok)
        {
            ok.Description = FormatDescription;
            ok.Headers ??= new Dictionary<string, IOpenApiHeader>(StringComparer.Ordinal);
            ok.Headers["Cache-Control"] = new OpenApiHeader
            {
                Description = "Always no-store: the stream is never cached.",
                Schema = new OpenApiSchema { Type = JsonSchemaType.String },
            };
        }

        if (operation.Responses.TryGetValue("503", out var unavailableResponse) &&
            unavailableResponse is OpenApiResponse unavailable)
        {
            unavailable.Description = "No stream is available: every slot of this instance is taken, or it has not read the publications yet.";
            unavailable.Headers ??= new Dictionary<string, IOpenApiHeader>(StringComparer.Ordinal);
            unavailable.Headers["Retry-After"] = new OpenApiHeader
            {
                Description = "Seconds to wait before opening the stream again.",
                Schema = new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int32" },
            };
        }

        return Task.CompletedTask;
    }
}
