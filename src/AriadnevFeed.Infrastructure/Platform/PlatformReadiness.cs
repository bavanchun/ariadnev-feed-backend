using AriadnevFeed.Application.Platform;
using AriadnevFeed.Domain.Platform;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace AriadnevFeed.Infrastructure.Platform;

internal sealed class PlatformReadiness(HealthCheckService health) : IPlatformReadiness
{
    public async Task<PlatformStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        var report = await health.CheckHealthAsync(
            registration => registration.Tags.Contains("ready", StringComparer.Ordinal),
            cancellationToken).ConfigureAwait(false);
        return report.Status == HealthStatus.Healthy ? PlatformStatus.Ready : PlatformStatus.Unavailable;
    }
}
