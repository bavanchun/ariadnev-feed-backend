using System.Diagnostics.Metrics;

namespace AriadnevFeed.Application.Feed;

public static class FeedTelemetry
{
    public const string MeterName = "AriadnevFeed.Feed";

    public const string ItemsCreatedMetric = "ariadnevfeed.feed.items_created";
    public const string ItemsRevisedMetric = "ariadnevfeed.feed.items_revised";
    public const string RevisionsIgnoredMetric = "ariadnevfeed.feed.revisions_ignored";

    public static readonly Meter Meter = new(MeterName);

    public static readonly Counter<long> ItemsCreated = Meter.CreateCounter<long>(
        ItemsCreatedMetric,
        description: "Number of new feed items stored in the read model.");

    public static readonly Counter<long> ItemsRevised = Meter.CreateCounter<long>(
        ItemsRevisedMetric,
        description: "Number of existing feed items updated with a newer revision.");

    public static readonly Counter<long> RevisionsIgnored = Meter.CreateCounter<long>(
        RevisionsIgnoredMetric,
        description: "Number of older or unchanged feed item revisions ignored.");
}
