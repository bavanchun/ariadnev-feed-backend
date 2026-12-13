using System.Text.Json;
using AriadnevFeed.Application;
using AriadnevFeed.Application.Platform;
using AriadnevFeed.Infrastructure.Persistence;
using AriadnevFeed.Infrastructure.Platform;
using AriadnevFeed.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using RabbitMQ.Client;
using Xunit;

namespace AriadnevFeed.Ingestion.IntegrationTests;

public sealed class SharedTransactionTests(PlatformContainers platform) : IClassFixture<PlatformContainers>
{
    private static readonly TimeSpan TestRetryDelay = TimeSpan.FromMilliseconds(200);
    private static readonly string[] QueueNames = ["platform.events", "platform.events.retry", "platform.events.dead"];

    [Fact]
    public async Task ModuleStateAndOutboxEventCommitTogetherAndRollBackTogetherOnFailure()
    {
        using var timeLimit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeLimit.CancelAfter(TimeSpan.FromSeconds(45));
        var token = timeLimit.Token;

        await using var source = NpgsqlDataSource.Create(platform.Postgres);
        await ResetStateAsync(source, token);

        await using var host = BuildHost(services =>
        {
            services.AddModuleDbContext<TestModuleDbContext>();
            services.AddCommand<WriteModuleEntry, WriteModuleEntryHandler>();
        });

        var committedId = Guid.CreateVersion7();
        var rolledBackId = Guid.CreateVersion7();

        await using (var scope = host.Services.CreateAsyncScope())
        {
            var outbox = scope.ServiceProvider.GetRequiredService<IOutbox>();
            Assert.Throws<InvalidOperationException>(() => outbox.Enqueue(new ModuleEntryRecorded(Guid.CreateVersion7())));

            var dispatcher = scope.ServiceProvider.GetRequiredService<Dispatcher>();
            await dispatcher.SendAsync(new WriteModuleEntry(committedId, "committed", FailAfterWrites: false), token);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                dispatcher.SendAsync(new WriteModuleEntry(rolledBackId, "rolled-back", FailAfterWrites: true), token));
        }

        Assert.Equal(1L, await CountAsync(source, "SELECT count(*) FROM test_module.entries", token));
        Assert.Equal(1L, await CountAsync(source, $"SELECT count(*) FROM test_module.entries WHERE id = '{committedId:D}'", token));
        Assert.Equal(0L, await CountAsync(source, $"SELECT count(*) FROM test_module.entries WHERE id = '{rolledBackId:D}'", token));
        Assert.Equal(1L, await CountAsync(source, "SELECT count(*) FROM platform.outbox_messages", token));
    }

    [Fact]
    public async Task AfterCommitEffectsRunOnceTheWorkIsVisibleAndNeverAfterARollBack()
    {
        using var timeLimit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeLimit.CancelAfter(TimeSpan.FromSeconds(45));
        var token = timeLimit.Token;

        await using var source = NpgsqlDataSource.Create(platform.Postgres);
        await ResetStateAsync(source, token);

        await using var host = BuildHost(services => services.AddModuleDbContext<TestModuleDbContext>());

        var committedId = Guid.CreateVersion7();
        var effects = new List<string>();
        long? rowsSeenByEffect = null;

        await using (var scope = host.Services.CreateAsyncScope())
        {
            var unitOfWork = scope.ServiceProvider.GetRequiredService<UnitOfWork>();
            var afterCommit = scope.ServiceProvider.GetRequiredService<IAfterCommit>();
            var moduleDb = scope.ServiceProvider.GetRequiredService<TestModuleDbContext>();
            Assert.Throws<InvalidOperationException>(() => afterCommit.Run(() => effects.Add("outside")));

            await Assert.ThrowsAsync<InvalidOperationException>(() => unitOfWork.ExecuteAsync(_ =>
            {
                moduleDb.Entries.Add(new TestModuleEntry { Id = Guid.CreateVersion7(), Label = "thrown" });
                afterCommit.Run(() => effects.Add("thrown"));
                throw new InvalidOperationException("Abort before commit.");
            }, token));

            await unitOfWork.ExecuteAsync(_ =>
            {
                moduleDb.Entries.Add(new TestModuleEntry { Id = committedId, Label = "committed" });
                afterCommit.Run(() => throw new InvalidOperationException("A failing effect must not fail committed work."));
                afterCommit.Run(() =>
                {
                    effects.Add("committed");
                    using var command = source.CreateCommand($"SELECT count(*) FROM test_module.entries WHERE id = '{committedId:D}'");
                    rowsSeenByEffect = (long?)command.ExecuteScalar();
                });
                return Task.CompletedTask;
            }, token);
        }

        await using (var scope = host.Services.CreateAsyncScope())
        {
            var unitOfWork = scope.ServiceProvider.GetRequiredService<UnitOfWork>();
            var afterCommit = scope.ServiceProvider.GetRequiredService<IAfterCommit>();
            var moduleDb = scope.ServiceProvider.GetRequiredService<TestModuleDbContext>();

            // The duplicate key fails in the database while the changes are flushed, before the commit.
            await Assert.ThrowsAsync<DbUpdateException>(() => unitOfWork.ExecuteAsync(_ =>
            {
                moduleDb.Entries.Add(new TestModuleEntry { Id = committedId, Label = "duplicate" });
                afterCommit.Run(() => effects.Add("duplicate"));
                return Task.CompletedTask;
            }, token));
        }

        Assert.Equal(["committed"], effects);
        Assert.Equal(1L, rowsSeenByEffect);
        Assert.Equal(1L, await CountAsync(source, "SELECT count(*) FROM test_module.entries", token));
    }

    [Fact]
    public async Task InboxDeliveryRollsBackBothInboxAndModuleWritesWhenProcessorThrows()
    {
        using var timeLimit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeLimit.CancelAfter(TimeSpan.FromSeconds(45));
        var token = timeLimit.Token;

        await using var source = NpgsqlDataSource.Create(platform.Postgres);
        await ResetStateAsync(source, token);

        await using var host = BuildHost(services =>
        {
            services.AddModuleDbContext<TestModuleDbContext>();
            services.AddSingleton(new FailureSwitch(failCount: int.MaxValue));
            services.AddIntegrationEvent<ModuleEntryRecorded, ModuleEntryProcessor>();
        });
        await host.StartAsync(token);

        await using var broker = await new ConnectionFactory { Uri = platform.Broker }.CreateConnectionAsync(token);
        await using var channel = await broker.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), token);

        await PublishAsync(channel, Guid.CreateVersion7(), new ModuleEntryRecorded(Guid.CreateVersion7()), token);
        await UntilAsync(async () =>
            await channel.MessageCountAsync("platform.events.dead", token).ConfigureAwait(false) == 1, token);

        Assert.Equal(0L, await CountAsync(source, "SELECT count(*) FROM platform.inbox_messages", token));
        Assert.Equal(0L, await CountAsync(source, "SELECT count(*) FROM test_module.entries", token));
        _ = await channel.BasicGetAsync("platform.events.dead", autoAck: true, token);
        await host.StopAsync(token);
    }

    [Fact]
    public async Task InboxDeliveryCommitsModuleWritesOnceAcrossRetryAndRedelivery()
    {
        using var timeLimit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeLimit.CancelAfter(TimeSpan.FromSeconds(45));
        var token = timeLimit.Token;

        await using var source = NpgsqlDataSource.Create(platform.Postgres);
        await ResetStateAsync(source, token);

        var attempts = new FailureSwitch(failCount: 1);
        await using var host = BuildHost(services =>
        {
            services.AddModuleDbContext<TestModuleDbContext>();
            services.AddSingleton(attempts);
            services.AddIntegrationEvent<ModuleEntryRecorded, ModuleEntryProcessor>();
        });
        await host.StartAsync(token);

        await using var broker = await new ConnectionFactory { Uri = platform.Broker }.CreateConnectionAsync(token);
        await using var channel = await broker.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), token);

        var messageId = Guid.CreateVersion7();
        var entryId = Guid.CreateVersion7();
        await PublishAsync(channel, messageId, new ModuleEntryRecorded(entryId), token);

        await UntilAsync(async () =>
            await CountAsync(source, "SELECT count(*) FROM platform.inbox_messages", token).ConfigureAwait(false) == 1 &&
            await CountAsync(source, "SELECT count(*) FROM test_module.entries", token).ConfigureAwait(false) == 1, token);

        Assert.Equal(2, attempts.Calls);

        // Redelivering the exact same message ID must be absorbed by the inbox with no duplicate module write.
        await PublishAsync(channel, messageId, new ModuleEntryRecorded(entryId), token);
        await PublishAsync(channel, Guid.CreateVersion7(), new ModuleEntryRecorded(Guid.CreateVersion7()), token);

        await UntilAsync(async () =>
            await CountAsync(source, "SELECT count(*) FROM platform.inbox_messages", token).ConfigureAwait(false) == 2 &&
            await CountAsync(source, "SELECT count(*) FROM test_module.entries", token).ConfigureAwait(false) == 2, token);

        Assert.Equal(1L, await CountAsync(source, $"SELECT count(*) FROM test_module.entries WHERE id = '{entryId:D}'", token));
        Assert.Equal(1, await ReadProcessedCountAsync(source, entryId, token));
        await host.StopAsync(token);
    }

    [Fact]
    public async Task DatabaseMigratorAppliesDiscoveredInfrastructureContextsAndSecondRunIsNoOp()
    {
        using var timeLimit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeLimit.CancelAfter(TimeSpan.FromSeconds(45));
        var token = timeLimit.Token;

        var infrastructureContexts = DatabaseMigrator.DiscoverContexts(typeof(PlatformDbContext).Assembly);
        Assert.NotEmpty(infrastructureContexts);
        Assert.Equal(typeof(PlatformDbContext), infrastructureContexts[0]);
        Assert.DoesNotContain(typeof(TestModuleDbContext), infrastructureContexts);

        var testContexts = DatabaseMigrator.DiscoverContexts(typeof(SharedTransactionTests).Assembly);
        Assert.Equal([typeof(PlatformOrderTestDbContext), typeof(AlphaTestModuleDbContext), typeof(TestModuleDbContext)], testContexts);

        var databaseName = "migrator_" + Guid.NewGuid().ToString("N")[..12];
        await using var adminSource = NpgsqlDataSource.Create(platform.Postgres);
        await using (var createDb = adminSource.CreateCommand($"CREATE DATABASE {databaseName}"))
        {
            await createDb.ExecuteNonQueryAsync(token);
        }

        try
        {
            var connectionBuilder = new NpgsqlConnectionStringBuilder(platform.Postgres)
            {
                Database = databaseName,
            };
            await using var targetSource = NpgsqlDataSource.Create(connectionBuilder.ConnectionString);
            var migrator = new DatabaseMigrator(targetSource);

            await migrator.MigrateAsync(token);

            var firstMigrations = await ReadAppliedMigrationsAsync(targetSource, token);
            Assert.NotEmpty(firstMigrations);
            Assert.Equal(0L, await CountAsync(targetSource, "SELECT count(*) FROM platform.outbox_messages", token));
            Assert.Equal(0L, await CountAsync(targetSource, "SELECT count(*) FROM platform.inbox_messages", token));

            // Second run must be a no-op and leave applied migrations intact.
            await migrator.MigrateAsync(token);

            var secondMigrations = await ReadAppliedMigrationsAsync(targetSource, token);
            Assert.Equal(firstMigrations, secondMigrations);
        }
        finally
        {
            await using var dropDb = adminSource.CreateCommand($"DROP DATABASE IF EXISTS {databaseName} WITH (FORCE)");
            await dropDb.ExecuteNonQueryAsync(token);
        }
    }

    private WebApplication BuildHost(Action<IServiceCollection> configureServices) =>
        IngestionHost.Build([], app =>
        {
            app.Configuration.AddInMemoryCollection(platform.ConnectionSettings);
            app.WebHost.UseUrls("http://127.0.0.1:0");
            Feed.TestHostExtensions.DisableBackgroundPolling(app.Services);
            app.Services.Configure<MessagingOptions>(options =>
            {
                options.InboxRetryDelay = TestRetryDelay;
                options.OutboxPollInterval = TimeSpan.FromMilliseconds(50);
                options.ReconnectDelay = TimeSpan.FromMilliseconds(50);
            });
            configureServices(app.Services);
        });

    private async Task ResetStateAsync(NpgsqlDataSource source, CancellationToken token)
    {
        var setup = source.CreateCommand("""
            CREATE SCHEMA IF NOT EXISTS test_module;
            CREATE TABLE IF NOT EXISTS test_module.entries (
                id uuid PRIMARY KEY,
                label text NOT NULL,
                processed_count integer NOT NULL DEFAULT 0
            );
            TRUNCATE TABLE test_module.entries, platform.outbox_messages, platform.inbox_messages;
            """);
        await using (setup.ConfigureAwait(false))
        {
            await setup.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }

        var broker = await new ConnectionFactory { Uri = platform.Broker }.CreateConnectionAsync(token).ConfigureAwait(false);
        await using (broker.ConfigureAwait(false))
        {
            foreach (var queue in QueueNames)
            {
                try
                {
                    var channel = await broker.CreateChannelAsync(cancellationToken: token).ConfigureAwait(false);
                    await using (channel.ConfigureAwait(false))
                    {
                        _ = await channel.QueuePurgeAsync(queue, token).ConfigureAwait(false);
                    }
                }
                catch (RabbitMQ.Client.Exceptions.OperationInterruptedException)
                {
                    // Queue does not exist yet on the first test in the fixture.
                }
            }
        }
    }

    private static async Task PublishAsync(IChannel channel, Guid id, ModuleEntryRecorded payload, CancellationToken token)
    {
        var properties = new BasicProperties
        {
            MessageId = id.ToString("D"),
            Type = ModuleEntryRecorded.Name,
            ContentType = "application/json",
            Persistent = true,
        };
        await channel.BasicPublishAsync(string.Empty, "platform.events", mandatory: true, properties,
            JsonSerializer.SerializeToUtf8Bytes(payload), token).ConfigureAwait(false);
    }

    private static async Task<long> CountAsync(NpgsqlDataSource source, string sql, CancellationToken token)
    {
        var command = source.CreateCommand(sql);
        await using (command.ConfigureAwait(false))
        {
            return Assert.IsType<long>(await command.ExecuteScalarAsync(token).ConfigureAwait(false));
        }
    }

    private static async Task<int> ReadProcessedCountAsync(NpgsqlDataSource source, Guid id, CancellationToken token)
    {
        var command = source.CreateCommand("SELECT processed_count FROM test_module.entries WHERE id = @id");
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.AddWithValue("id", id);
            return Assert.IsType<int>(await command.ExecuteScalarAsync(token).ConfigureAwait(false));
        }
    }

    private static async Task<string[]> ReadAppliedMigrationsAsync(NpgsqlDataSource source, CancellationToken token)
    {
        var command = source.CreateCommand("""SELECT "MigrationId" FROM platform.__ef_migrations ORDER BY "MigrationId" """);
        await using (command.ConfigureAwait(false))
        {
            var results = new List<string>();
            var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    results.Add(reader.GetString(0));
                }
            }

            return results.ToArray();
        }
    }

    private static async Task UntilAsync(Func<Task<bool>> condition, CancellationToken token)
    {
        while (!await condition().ConfigureAwait(false))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), token).ConfigureAwait(false);
        }
    }

    private sealed class TestModuleEntry
    {
        public Guid Id { get; set; }
        public string Label { get; set; } = string.Empty;
        public int ProcessedCount { get; set; }
    }

    private sealed class TestModuleDbContext(DbContextOptions<TestModuleDbContext> options)
        : DbContext(options), IModuleDbContext
    {
        public static string Schema => "test_module";

        public DbSet<TestModuleEntry> Entries => Set<TestModuleEntry>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            ArgumentNullException.ThrowIfNull(modelBuilder);
            modelBuilder.HasDefaultSchema(Schema);
            modelBuilder.Entity<TestModuleEntry>(table =>
            {
                table.ToTable("entries");
                table.HasKey(row => row.Id);
                table.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
                table.Property(row => row.Label).HasColumnName("label");
                table.Property(row => row.ProcessedCount).HasColumnName("processed_count");
            });
        }
    }

    private sealed class AlphaTestModuleDbContext(DbContextOptions<AlphaTestModuleDbContext> options)
        : DbContext(options), IModuleDbContext
    {
        public static string Schema => "alpha_module";
    }

    private sealed class PlatformOrderTestDbContext(DbContextOptions<PlatformOrderTestDbContext> options)
        : DbContext(options), IModuleDbContext
    {
        public static string Schema => "platform";
    }

    private sealed record WriteModuleEntry(Guid Id, string Label, bool FailAfterWrites) : ICommand;

    private sealed record ModuleEntryRecorded(Guid Id) : IIntegrationEvent
    {
        public static string Name => "test.module-entry-recorded";
    }

    private sealed class WriteModuleEntryHandler(TestModuleDbContext moduleDb, IOutbox outbox)
        : ICommandHandler<WriteModuleEntry>
    {
        public async Task HandleAsync(WriteModuleEntry command, CancellationToken cancellationToken)
        {
            moduleDb.Entries.Add(new TestModuleEntry
            {
                Id = command.Id,
                Label = command.Label,
                ProcessedCount = 0,
            });
            outbox.Enqueue(new ModuleEntryRecorded(command.Id));
            if (command.FailAfterWrites)
            {
                await moduleDb.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                throw new InvalidOperationException("Abort shared transaction after module and outbox writes.");
            }
        }
    }

    private sealed class FailureSwitch(int failCount)
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public bool ShouldFailNext() => Interlocked.Increment(ref _calls) <= failCount;
    }

    private sealed class ModuleEntryProcessor(TestModuleDbContext moduleDb, FailureSwitch failureSwitch)
        : IIntegrationEventProcessor<ModuleEntryRecorded>
    {
        public async Task HandleAsync(ModuleEntryRecorded integrationEvent, CancellationToken cancellationToken)
        {
            var existing = await moduleDb.Entries.FindAsync([integrationEvent.Id], cancellationToken).ConfigureAwait(false);
            if (existing is null)
            {
                moduleDb.Entries.Add(new TestModuleEntry
                {
                    Id = integrationEvent.Id,
                    Label = "from-inbox",
                    ProcessedCount = 1,
                });
            }
            else
            {
                existing.ProcessedCount++;
            }

            if (failureSwitch.ShouldFailNext())
            {
                await moduleDb.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                throw new InvalidOperationException("Simulated processor failure after module write.");
            }
        }
    }
}
