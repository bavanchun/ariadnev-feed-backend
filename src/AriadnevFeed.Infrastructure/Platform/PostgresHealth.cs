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

internal sealed class PostgresHealth(IServiceProvider services) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var source = services.GetRequiredService<NpgsqlDataSource>();
        var probe = source.CreateCommand("SELECT published_at FROM platform.outbox_messages LIMIT 0");
        await using (probe.ConfigureAwait(false))
        {
            await probe.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return HealthCheckResult.Healthy();
        }
    }
}
