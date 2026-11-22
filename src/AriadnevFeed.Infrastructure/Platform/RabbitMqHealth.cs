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

internal sealed class RabbitMqHealth(IServiceProvider services) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var connection = await services.GetRequiredService<ConnectionFactory>().CreateConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            return connection.IsOpen ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy();
        }
    }
}
