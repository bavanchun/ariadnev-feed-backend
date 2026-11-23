using System.Text.Json;
using AriadnevFeed.Application;
using AriadnevFeed.Application.Platform;
using AriadnevFeed.Contracts.Ingestion.V1;
using AriadnevFeed.Infrastructure.Platform;
using AriadnevFeed.Ingestion.IntegrationTests.Feed;
using AriadnevFeed.Tests.Support;
using Grpc.Health.V1;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using RabbitMQ.Client;
using Xunit;

namespace AriadnevFeed.Ingestion.IntegrationTests;

public sealed class MessagingTests(PlatformContainers platform) : IClassFixture<PlatformContainers>
{
    [Fact]
    public async Task CommitsAndPublishesOnceRollsBackFailuresAndDeadLettersInvalidDeliveries()
    {
        using var timeLimit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeLimit.CancelAfter(TimeSpan.FromSeconds(45));
        var token = timeLimit.Token;
        await using var source = NpgsqlDataSource.Create(platform.Postgres);
        await using (var create = source.CreateCommand("""
            CREATE TABLE platform.test_state (id uuid PRIMARY KEY, deliveries integer NOT NULL DEFAULT 0)
            """))
        {
            await create.ExecuteNonQueryAsync(token);
        }

        await using var host = IngestionHost.Build([], app =>
        {
            app.Configuration.AddInMemoryCollection(platform.ConnectionSettings);
            app.WebHost.UseUrls("http://127.0.0.1:0");
            app.Services.DisableBackgroundPolling();
            app.Services.AddCommand<RecordState, RecordStateHandler>();
            app.Services.AddIntegrationEvent<StateRecorded, StateRecordedProcessor>();
        });
        await host.StartAsync(token);
        using var grpc = GrpcChannel.ForAddress(host.Urls.Single());
        var grpcHealth = new Health.HealthClient(grpc);
        Assert.Equal(HealthCheckResponse.Types.ServingStatus.Serving,
            (await grpcHealth.CheckAsync(new HealthCheckRequest(), cancellationToken: token)).Status);
        var grpcStatus = new IngestionStatus.IngestionStatusClient(grpc);
        Assert.Equal("ready", (await grpcStatus.GetStatusAsync(new GetStatusRequest(), cancellationToken: token)).Status);

        var committed = Guid.CreateVersion7();
        var rolledBack = Guid.CreateVersion7();
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var dispatcher = scope.ServiceProvider.GetRequiredService<Dispatcher>();
            await dispatcher.SendAsync(new RecordState(committed, RollBack: false), token);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                dispatcher.SendAsync(new RecordState(rolledBack, RollBack: true), token));
        }

        Assert.Equal(1L, await CountAsync(source, "SELECT count(*) FROM platform.test_state", token));
        Assert.Equal(1L, await CountAsync(source, "SELECT count(*) FROM platform.outbox_messages", token));
        await UntilAsync(async () => await CountAsync(source,
            "SELECT count(*) FROM platform.outbox_messages WHERE published_at IS NOT NULL", token).ConfigureAwait(false) == 1 &&
            await CountAsync(source, "SELECT count(*) FROM platform.inbox_messages", token).ConfigureAwait(false) == 1, token);

        await using var broker = await new ConnectionFactory { Uri = platform.Broker }.CreateConnectionAsync(token);
        await using var channel = await broker.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), token);
        await using var readId = source.CreateCommand("SELECT id FROM platform.outbox_messages");
        var originalId = Assert.IsType<Guid>(await readId.ExecuteScalarAsync(token));

        await PublishAsync(channel, originalId, StateRecorded.Name, committed, token);
        await PublishAsync(channel, Guid.CreateVersion7(), "unrecognised", committed, token);
        await UntilAsync(async () => await channel.MessageCountAsync("platform.events.dead", token).ConfigureAwait(false) == 1, token);

        Assert.Equal(1L, await CountAsync(source, "SELECT count(*) FROM platform.inbox_messages", token));
        await using var readDeliveries = source.CreateCommand("SELECT deliveries FROM platform.test_state");
        Assert.Equal(1, Assert.IsType<int>(await readDeliveries.ExecuteScalarAsync(token)));
        await host.StopAsync(token);
    }

    private static async Task<long> CountAsync(NpgsqlDataSource source, string sql, CancellationToken token)
    {
        var command = source.CreateCommand(sql);
        await using (command.ConfigureAwait(false))
        {
            return Assert.IsType<long>(await command.ExecuteScalarAsync(token).ConfigureAwait(false));
        }
    }

    private static async Task UntilAsync(Func<Task<bool>> condition, CancellationToken token)
    {
        while (!await condition().ConfigureAwait(false))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), token).ConfigureAwait(false);
        }
    }

    private static async Task PublishAsync(IChannel channel, Guid id, string name, Guid state, CancellationToken token)
    {
        var properties = new BasicProperties { MessageId = id.ToString("D"), Type = name, Persistent = true };
        await channel.BasicPublishAsync(string.Empty, "platform.events", mandatory: true, properties,
            JsonSerializer.SerializeToUtf8Bytes(new StateRecorded(state)), token).ConfigureAwait(false);
    }

    private sealed record RecordState(Guid Id, bool RollBack) : ICommand;

    private sealed record StateRecorded(Guid Id) : IIntegrationEvent
    {
        public static string Name => "test.state-recorded";
    }

    private sealed class RecordStateHandler(PlatformDbContext database, IOutbox outbox) : ICommandHandler<RecordState>
    {
        public async Task HandleAsync(RecordState command, CancellationToken cancellationToken)
        {
            await database.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO platform.test_state (id) VALUES ({command.Id})", cancellationToken).ConfigureAwait(false);
            outbox.Enqueue(new StateRecorded(command.Id));
            if (command.RollBack)
            {
                await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                throw new InvalidOperationException("Abort the test transaction.");
            }
        }
    }

    private sealed class StateRecordedProcessor(PlatformDbContext database) : IIntegrationEventProcessor<StateRecorded>
    {
        public async Task HandleAsync(StateRecorded integrationEvent, CancellationToken cancellationToken)
        {
            var updated = await database.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE platform.test_state SET deliveries = deliveries + 1 WHERE id = {integrationEvent.Id}", cancellationToken).ConfigureAwait(false);
            Assert.Equal(1, updated);
        }
    }
}
