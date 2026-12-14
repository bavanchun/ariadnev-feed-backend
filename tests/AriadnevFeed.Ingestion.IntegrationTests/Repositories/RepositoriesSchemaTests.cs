using AriadnevFeed.Infrastructure.Repositories;
using AriadnevFeed.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace AriadnevFeed.Ingestion.IntegrationTests.Repositories;

public sealed class RepositoriesSchemaTests(PlatformContainers platform) : IClassFixture<PlatformContainers>
{
    [Fact]
    public async Task MigrationCreatesTheSnapshotTablePartitionedByMonthForThisAndTheNextTwoMonths()
    {
        var token = TestContext.Current.CancellationToken;
        await using var source = NpgsqlDataSource.Create(platform.Postgres);

        Assert.Equal(
            ["r by RANGE (snapshot_date)"],
            await ReadAsync(
                source,
                """
                SELECT partstrat::text || ' by ' || pg_get_partkeydef(partrelid)
                FROM pg_partitioned_table
                WHERE partrelid = 'repositories.star_snapshots'::regclass
                """,
                token));

        var thisMonth = await ReadMonthAsync(source, token);
        var expected = Enumerable.Range(0, 3)
            .Select(offset => thisMonth.AddMonths(offset))
            .Select(month => FormattableString.Invariant(
                $"star_snapshots_y{month:yyyy}m{month:MM} FOR VALUES FROM ('{month:yyyy-MM-dd}') TO ('{month.AddMonths(1):yyyy-MM-dd}')"))
            .ToArray();

        // A default partition would appear here too, so the list also proves there is none.
        Assert.Equal(
            expected,
            await ReadAsync(
                source,
                """
                SELECT child.relname || ' ' || pg_get_expr(child.relpartbound, child.oid)
                FROM pg_inherits
                JOIN pg_class child ON child.oid = pg_inherits.inhrelid
                WHERE pg_inherits.inhparent = 'repositories.star_snapshots'::regclass
                ORDER BY child.relname
                """,
                token));
    }

    [Fact]
    public async Task MigratedTablesMatchTheModelIncludingTheHandWrittenSnapshotTable()
    {
        var token = TestContext.Current.CancellationToken;
        await using var source = NpgsqlDataSource.Create(platform.Postgres);
        await using var context = CreateContext(platform.Postgres);
        var model = context.GetService<IDesignTimeModel>().Model.GetRelationalModel();

        var modelColumns = model.Tables
            .SelectMany(table => table.Columns.Select(column =>
                $"{table.Name}.{column.Name} {column.StoreType} {(column.IsNullable ? "null" : "not null")}"))
            .Order(StringComparer.Ordinal)
            .ToArray();
        var databaseColumns = await ReadAsync(
            source,
            """
            SELECT c.relname || '.' || a.attname || ' ' || format_type(a.atttypid, a.atttypmod)
                || CASE WHEN a.attnotnull THEN ' not null' ELSE ' null' END
            FROM pg_attribute a
            JOIN pg_class c ON c.oid = a.attrelid
            WHERE c.relnamespace = 'repositories'::regnamespace
              AND c.relkind IN ('r', 'p') AND NOT c.relispartition AND c.relname <> '__ef_migrations'
              AND a.attnum > 0 AND NOT a.attisdropped
            """,
            token);

        Assert.Equal(7, model.Tables.Count());
        Assert.Equal(modelColumns, databaseColumns.Order(StringComparer.Ordinal).ToArray());

        var modelKeys = model.Tables
            .SelectMany(table => table.UniqueConstraints.Select(key => key.Name)
                .Concat(table.Indexes.Select(index => index.Name))
                .Concat(table.ForeignKeyConstraints.Select(foreignKey => foreignKey.Name)))
            .Order(StringComparer.Ordinal)
            .ToArray();
        var databaseKeys = await ReadAsync(
            source,
            """
            SELECT c.relname
            FROM pg_index i
            JOIN pg_class c ON c.oid = i.indexrelid
            JOIN pg_class t ON t.oid = i.indrelid
            WHERE t.relnamespace = 'repositories'::regnamespace
              AND NOT t.relispartition AND t.relname <> '__ef_migrations'
            UNION ALL
            SELECT conname FROM pg_constraint
            WHERE connamespace = 'repositories'::regnamespace AND contype = 'f' AND conparentid = 0
            """,
            token);

        Assert.Equal(modelKeys, databaseKeys.Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task SnapshotOutsideEveryPartitionIsRefused()
    {
        var token = TestContext.Current.CancellationToken;
        await using var source = NpgsqlDataSource.Create(platform.Postgres);
        var repositoryId = await InsertRepositoryAsync(source, token);
        var beyondLastPartition = (await ReadMonthAsync(source, token)).AddMonths(3);

        var failure = await Assert.ThrowsAsync<PostgresException>(
            () => InsertSnapshotAsync(source, repositoryId, beyondLastPartition, token));

        Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
        Assert.Contains("no partition", failure.MessageText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RepositoryHasAtMostOneSnapshotADay()
    {
        var token = TestContext.Current.CancellationToken;
        await using var source = NpgsqlDataSource.Create(platform.Postgres);
        var repositoryId = await InsertRepositoryAsync(source, token);
        var day = await ReadMonthAsync(source, token);

        await InsertSnapshotAsync(source, repositoryId, day, token);
        await InsertSnapshotAsync(source, repositoryId, day.AddDays(1), token);
        var failure = await Assert.ThrowsAsync<PostgresException>(
            () => InsertSnapshotAsync(source, repositoryId, day, token));

        Assert.Equal(PostgresErrorCodes.UniqueViolation, failure.SqlState);
    }

    [Fact]
    public async Task MigrationCanBeRevertedAndAppliedAgain()
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = NpgsqlDataSource.Create(platform.Postgres);
        await ExecuteAsync(server, "CREATE DATABASE repositories_revert", token);
        var connection = new NpgsqlConnectionStringBuilder(platform.Postgres) { Database = "repositories_revert" }.ConnectionString;
        await using var source = NpgsqlDataSource.Create(connection);
        await using var context = CreateContext(connection);
        var migrator = context.GetService<IMigrator>();
        const string countTables = """
            SELECT count(*)::text FROM pg_class
            WHERE relnamespace = 'repositories'::regnamespace AND relkind IN ('r', 'p') AND relname <> '__ef_migrations'
            """;

        await migrator.MigrateAsync(cancellationToken: token);
        Assert.Equal(["10"], await ReadAsync(source, countTables, token));

        await migrator.MigrateAsync(Migration.InitialDatabase, token);
        Assert.Equal(["0"], await ReadAsync(source, countTables, token));

        await migrator.MigrateAsync(cancellationToken: token);
        Assert.Equal(["10"], await ReadAsync(source, countTables, token));
    }

    private static RepositoriesDbContext CreateContext(string connectionString) =>
        new(new DbContextOptionsBuilder<RepositoriesDbContext>()
            .UseNpgsql(connectionString, config => config.MigrationsHistoryTable("__ef_migrations", RepositoriesDbContext.Schema))
            .Options);

    private static async Task<DateOnly> ReadMonthAsync(NpgsqlDataSource source, CancellationToken token)
    {
        var command = source.CreateCommand("SELECT date_trunc('month', now() AT TIME ZONE 'UTC')::date");
        await using (command.ConfigureAwait(false))
        {
            var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                Assert.True(await reader.ReadAsync(token).ConfigureAwait(false));
                return await reader.GetFieldValueAsync<DateOnly>(0, token).ConfigureAwait(false);
            }
        }
    }

    private static async Task<Guid> InsertRepositoryAsync(NpgsqlDataSource source, CancellationToken token)
    {
        var id = Guid.CreateVersion7();
        var command = source.CreateCommand(
            """
            INSERT INTO repositories.repositories (
                id, github_node_id, owner, name, full_name_key, topics, is_fork, is_archived, stars, forks,
                github_created_at, first_tracked_on, state, state_changed_at, discovered_via)
            VALUES ($1, $2, 'owner', $2, 'owner/' || $2, '{}', false, false, 0, 0, now(), current_date, 'active', now(), 'seed')
            """);
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
            command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = id.ToString("N") });
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            return id;
        }
    }

    private static async Task InsertSnapshotAsync(
        NpgsqlDataSource source, Guid repositoryId, DateOnly day, CancellationToken token)
    {
        var command = source.CreateCommand(
            """
            INSERT INTO repositories.star_snapshots (id, repository_id, snapshot_date, captured_at, stars, forks)
            VALUES ($1, $2, $3, now(), 1, 0)
            """);
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = Guid.CreateVersion7() });
            command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = repositoryId });
            command.Parameters.Add(new NpgsqlParameter<DateOnly> { TypedValue = day });
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
    }

    private static async Task ExecuteAsync(NpgsqlDataSource source, string sql, CancellationToken token)
    {
        var command = source.CreateCommand(sql);
        await using (command.ConfigureAwait(false))
        {
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
    }

    private static async Task<string[]> ReadAsync(NpgsqlDataSource source, string sql, CancellationToken token)
    {
        var command = source.CreateCommand(sql);
        await using (command.ConfigureAwait(false))
        {
            var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                var values = new List<string>();
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    values.Add(reader.GetString(0));
                }

                return [.. values];
            }
        }
    }
}
