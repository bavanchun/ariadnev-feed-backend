using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace AriadnevFeed.Application.Ingestion;

public static class IngestionTelemetry
{
    public const string SourceName = "AriadnevFeed.Ingestion";
    public const string PollActivityName = "poll feed source";
    public const string SourceKeyAttribute = "ariadnevfeed.source.key";
    public const string EntriesParsedAttribute = "ariadnevfeed.entries.parsed";
    public const string EntriesDiscoveredAttribute = "ariadnevfeed.entries.discovered";
    public const string EntriesSkippedAttribute = "ariadnevfeed.entries.skipped";

    public const string FetchesMetric = "ariadnevfeed.ingestion.fetches";
    public const string EntriesDiscoveredMetric = "ariadnevfeed.ingestion.entries_discovered";
    public const string EntriesSkippedMetric = "ariadnevfeed.ingestion.entries_skipped";

    public const string OutcomeTag = "outcome";
    public const string OutcomeUpdated = "updated";
    public const string OutcomeNotModified = "not_modified";
    public const string OutcomeFailed = "failed";

    public static readonly ActivitySource ActivitySource = new(SourceName);
    public static readonly Meter Meter = new(SourceName);

    public static readonly Counter<long> Fetches = Meter.CreateCounter<long>(
        FetchesMetric,
        description: "Number of feed source fetch attempts by outcome.");

    public static readonly Counter<long> EntriesDiscovered = Meter.CreateCounter<long>(
        EntriesDiscoveredMetric,
        description: "Number of new or changed feed entries enqueued.");

    public static readonly Counter<long> EntriesSkipped = Meter.CreateCounter<long>(
        EntriesSkippedMetric,
        description: "Number of invalid feed entries skipped during parsing.");

    public static Activity? StartPollActivity(string sourceKey)
    {
        var activity = ActivitySource.StartActivity(PollActivityName, ActivityKind.Internal);
        if (activity is not null && activity.IsAllDataRequested)
        {
            activity.SetTag(SourceKeyAttribute, sourceKey);
        }

        return activity;
    }

    public static void RecordFetchOutcome(string outcome) =>
        Fetches.Add(1, new KeyValuePair<string, object?>(OutcomeTag, outcome));
}
