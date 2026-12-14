using System.Globalization;
using AriadnevFeed.Application.Repositories;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace AriadnevFeed.Infrastructure.Repositories;

internal sealed partial class PartitionMaintenance(
    NpgsqlDataSource dataSource,
    ILogger<PartitionMaintenance> logger) : IPartitionMaintenance
{
    public async Task<IReadOnlyList<DateOnly>> EnsureAsync(
        DateOnly from,
        DateOnly through,
        CancellationToken cancellationToken)
    {
        var missing = new List<DateOnly>();
        for (var month = new DateOnly(from.Year, from.Month, 1); month <= through; month = month.AddMonths(1))
        {
            var name = string.Create(CultureInfo.InvariantCulture, $"star_snapshots_y{month:yyyy}m{month:MM}");
            try
            {
                await CreateAsync(name, month, cancellationToken).ConfigureAwait(false);
            }
            catch (PostgresException exception)
            {
                LogCreationFailed(logger, name, exception.SqlState);
            }

            // A table of the same name that is not a partition satisfies "IF NOT EXISTS", so look for itself.
            if (!await IsAttachedAsync(name, cancellationToken).ConfigureAwait(false))
            {
                missing.Add(month);
            }
        }

        return missing;
    }

    private async Task CreateAsync(string name, DateOnly month, CancellationToken cancellationToken)
    {
        // Partition bounds cannot be parameters; the name and dates come from the month alone.
        var sql = string.Create(
            CultureInfo.InvariantCulture,
            $"""
             CREATE TABLE IF NOT EXISTS repositories.{name} PARTITION OF repositories.star_snapshots
             FOR VALUES FROM ('{month:yyyy-MM-dd}') TO ('{month.AddMonths(1):yyyy-MM-dd}')
             """);
        var command = dataSource.CreateCommand(sql);
        await using (command.ConfigureAwait(false))
        {
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<bool> IsAttachedAsync(string name, CancellationToken cancellationToken)
    {
        var command = dataSource.CreateCommand(
            """
            SELECT EXISTS (
                SELECT 1 FROM pg_inherits
                JOIN pg_class child ON child.oid = pg_inherits.inhrelid
                WHERE pg_inherits.inhparent = 'repositories.star_snapshots'::regclass AND child.relname = @name)
            """);
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.AddWithValue("name", name);
            return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Creating partition {Partition} failed with SQL state {SqlState}.")]
    private static partial void LogCreationFailed(ILogger logger, string partition, string sqlState);
}
