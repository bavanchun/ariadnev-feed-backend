using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace AriadnevFeed.Application.Repositories;

public static class RepositoriesTelemetry
{
    public const string SourceName = "AriadnevFeed.Repositories";
    public const string MeterName = "AriadnevFeed.Repositories";

    public static readonly ActivitySource ActivitySource = new(SourceName);
    public static readonly Meter Meter = new(MeterName);

    public static readonly Counter<long> GitHubRequests =
        Meter.CreateCounter<long>("ariadnevfeed.repositories.github.requests");

    public static readonly Gauge<int> GitHubPointsRemaining =
        Meter.CreateGauge<int>("ariadnevfeed.repositories.github.points_remaining");

    public static readonly Gauge<double> GitHubTokenExpiresInDays =
        Meter.CreateGauge<double>("ariadnevfeed.repositories.github.token_expires_in_days");

    public static readonly Counter<long> Candidates =
        Meter.CreateCounter<long>("ariadnevfeed.repositories.candidates");

    public static readonly Gauge<int> Tracked =
        Meter.CreateGauge<int>("ariadnevfeed.repositories.tracked");

    public static readonly Counter<long> SnapshotsWritten =
        Meter.CreateCounter<long>("ariadnevfeed.repositories.snapshots_written");

    public static readonly Gauge<double> SweepCoverage =
        Meter.CreateGauge<double>("ariadnevfeed.repositories.sweep_coverage");

    public static readonly Histogram<double> SweepDuration =
        Meter.CreateHistogram<double>("ariadnevfeed.repositories.sweep_duration", unit: "s");

    public static readonly Counter<long> PartitionFailures =
        Meter.CreateCounter<long>("ariadnevfeed.repositories.partition_failures");

    public static readonly Counter<long> RankingsPublished =
        Meter.CreateCounter<long>("ariadnevfeed.repositories.rankings_published");

    public static readonly Gauge<int> RankingEligible =
        Meter.CreateGauge<int>("ariadnevfeed.repositories.ranking_eligible");

    public static readonly Gauge<double> LastPublicationAge =
        Meter.CreateGauge<double>("ariadnevfeed.repositories.last_publication_age", unit: "s");

    public static readonly Counter<long> RankingsLate =
        Meter.CreateCounter<long>("ariadnevfeed.repositories.rankings_late");

    /// <summary>Ranking event streams open on this instance.</summary>
    public static readonly UpDownCounter<long> LiveConnections =
        Meter.CreateUpDownCounter<long>("ariadnevfeed.repositories.live.connections");

    /// <summary>Ranking event streams refused because the instance holds its maximum.</summary>
    public static readonly Counter<long> LiveConnectionsRejected =
        Meter.CreateCounter<long>("ariadnevfeed.repositories.live.connections_rejected");

    /// <summary>Ranking events written to streams, replayed ones included.</summary>
    public static readonly Counter<long> LiveEventsSent =
        Meter.CreateCounter<long>("ariadnevfeed.repositories.live.events_sent");

    /// <summary>Polls for a new ranking publication that failed.</summary>
    public static readonly Counter<long> LiveWatchFailures =
        Meter.CreateCounter<long>("ariadnevfeed.repositories.live.watch_failures");

    public const string DiscoverSpan = "discover repositories";
    public const string ArchiveSpan = "import gh archive";
    public const string SweepSpan = "collect star snapshots";
    public const string MaintainSpan = "maintain repositories";
    public const string RankingSpan = "compute rankings";
    public const string RunKeyAttribute = "ariadnevfeed.job.run_key";
    public const string OutcomeAttribute = "ariadnevfeed.job.outcome";

    public static void RecordCandidate(string source, string outcome, string? reason = null)
    {
        var tags = new TagList { { "source", source }, { "outcome", outcome } };
        if (reason is not null)
        {
            tags.Add("reason", reason);
        }

        Candidates.Add(1, tags);
    }
}
