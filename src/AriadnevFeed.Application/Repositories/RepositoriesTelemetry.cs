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
}
