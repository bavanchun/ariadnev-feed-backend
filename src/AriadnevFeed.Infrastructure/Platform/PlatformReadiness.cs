using AriadnevFeed.Application;
using AriadnevFeed.Application.Platform;
using AriadnevFeed.Domain.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;
using RabbitMQ.Client;
using StackExchange.Redis;

namespace AriadnevFeed.Infrastructure.Platform;

internal sealed class PlatformReadiness(HealthCheckService health) : IPlatformReadiness
{
    public async Task<PlatformStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        var report = await health.CheckHealthAsync(cancellationToken).ConfigureAwait(false);
        return report.Status == HealthStatus.Healthy ? PlatformStatus.Ready : PlatformStatus.Unavailable;
    }
}
