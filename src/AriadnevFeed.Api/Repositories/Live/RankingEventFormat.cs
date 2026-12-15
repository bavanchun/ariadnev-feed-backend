using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using AriadnevFeed.Application.Repositories.Queries;
using AriadnevFeed.Domain.Repositories;

namespace AriadnevFeed.Api.Repositories.Live;

/// <summary>
/// The <c>text/event-stream</c> framing of the ranking stream. Every frame ends with a blank line, and an event's
/// data is one line of JSON, so no field ever spans lines.
/// </summary>
public static class RankingEventFormat
{
    public const string MediaType = "text/event-stream";
    public const string EventName = "rankings-published";

    /// <summary>How long a client waits before it reconnects after the stream ends.</summary>
    public const int RetryMilliseconds = 10_000;

    /// <summary>The comment an idle stream sends to keep proxies from closing it.</summary>
    public const string Heartbeat = ": keep-alive\n\n";

    private const string DateFormat = "yyyy-MM-dd";

    /// <summary>The largest share by which a stream's lifetime is shortened, so streams do not all end together.</summary>
    public const double LifetimeJitter = 0.1;

    /// <summary>
    /// The frame a stream opens with: the reconnection delay and, when given, the ID of the newest publication the
    /// client is now up to date with. An ID without data sets the client's last event ID without firing an event,
    /// so even a client that never received an event reconnects with <c>Last-Event-ID</c>.
    /// </summary>
    public static string Opening(DateOnly? lastEventId) =>
        lastEventId is { } id
            ? string.Create(CultureInfo.InvariantCulture, $"retry: {RetryMilliseconds}\nid: {EventId(id)}\n\n")
            : string.Create(CultureInfo.InvariantCulture, $"retry: {RetryMilliseconds}\n\n");

    /// <summary>
    /// The lifetime of one stream: <paramref name="maxLifetime"/> shortened by up to <see cref="LifetimeJitter"/>,
    /// as <paramref name="sample"/> (from 0 inclusive to 1 exclusive) goes from 0 to 1, but never shorter than
    /// <paramref name="minimum"/> (one heartbeat interval) unless the maximum itself is.
    /// </summary>
    public static TimeSpan Lifetime(TimeSpan maxLifetime, double sample, TimeSpan minimum)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sample, 0d);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(sample, 1d);
        var jittered = maxLifetime - (maxLifetime * (LifetimeJitter * sample));
        var floor = minimum < maxLifetime ? minimum : maxLifetime;
        return jittered > floor ? jittered : floor;
    }

    public static string EventId(DateOnly asOf) => asOf.ToString(DateFormat, CultureInfo.InvariantCulture);

    public static string Event(RankingPublicationRow publication)
    {
        ArgumentNullException.ThrowIfNull(publication);

        var data = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(data))
        {
            json.WriteStartObject();
            json.WriteString("asOf", EventId(publication.AsOf));
            json.WriteStartArray("periods");
            foreach (var period in publication.Periods)
            {
                json.WriteStringValue(period.ToKey());
            }

            json.WriteEndArray();
            json.WriteString("publishedAt", publication.PublishedAt.ToUniversalTime());
            json.WriteEndObject();
        }

        return $"id: {EventId(publication.AsOf)}\nevent: {EventName}\ndata: {Encoding.UTF8.GetString(data.WrittenSpan)}\n\n";
    }

    /// <summary>
    /// Reads a <c>Last-Event-ID</c> header. Only a calendar date written as this stream writes its IDs is one; any
    /// other value is ignored, as if the header were absent.
    /// </summary>
    public static bool TryParseLastEventId(string? value, out DateOnly asOf)
    {
        asOf = default;
        return value is { Length: 10 } &&
               DateOnly.TryParseExact(value, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out asOf);
    }

    /// <summary>
    /// The publications a client that last saw <paramref name="lastSeen"/> missed, oldest first and at most the
    /// <see cref="GetLatestPublications.MaxTake"/> newest. None when the client named no valid ID.
    /// </summary>
    public static IReadOnlyList<RankingPublicationRow> Replay(
        IReadOnlyList<RankingPublicationRow> latest,
        DateOnly? lastSeen)
    {
        ArgumentNullException.ThrowIfNull(latest);
        if (lastSeen is not { } after)
        {
            return [];
        }

        return
        [
            .. latest.Where(publication => publication.AsOf > after)
                .OrderByDescending(publication => publication.AsOf)
                .Take(GetLatestPublications.MaxTake)
                .OrderBy(publication => publication.AsOf),
        ];
    }
}
