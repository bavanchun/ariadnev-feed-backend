using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace AriadnevFeed.Application.Repositories;

public static class RepositoriesTelemetry
{
    public const string SourceName = "AriadnevFeed.Repositories";
    public const string MeterName = "AriadnevFeed.Repositories";

    public static readonly ActivitySource ActivitySource = new(SourceName);
    public static readonly Meter Meter = new(MeterName);
}
