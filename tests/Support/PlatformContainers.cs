using AriadnevFeed.Infrastructure.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;
using Testcontainers.Redis;
using Xunit;

namespace AriadnevFeed.Tests.Support;

public sealed class PlatformContainers : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("pgvector/pgvector:0.8.7-pg18")
        .WithDatabase("platform")
        .WithPassword(Guid.NewGuid().ToString("N"))
        .Build();
    private readonly RedisContainer _valkey = new RedisBuilder("valkey/valkey:9.2.0").Build();
    private readonly RabbitMqContainer _broker = new RabbitMqBuilder("rabbitmq:4.3.7-management")
        .WithPassword(Guid.NewGuid().ToString("N"))
        .Build();

    public string Postgres => _postgres.GetConnectionString();
    public Uri Broker => new(_broker.GetConnectionString());

    public IReadOnlyDictionary<string, string?> ConnectionSettings => new Dictionary<string, string?>(StringComparer.Ordinal)
    {
        ["ConnectionStrings:platform"] = Postgres,
        ["ConnectionStrings:valkey"] = _valkey.GetConnectionString(),
        ["ConnectionStrings:broker"] = Broker.AbsoluteUri,
    };

    public async ValueTask InitializeAsync()
    {
        var token = TestContext.Current.CancellationToken;
        await Task.WhenAll(_postgres.StartAsync(token), _valkey.StartAsync(token), _broker.StartAsync(token)).ConfigureAwait(false);
        var backup = await _postgres.ExecAsync(
            ["pg_dump", "--username=postgres", "--dbname=platform", "--format=custom", "--file=/tmp/platform-before-migration.dump"],
            token).ConfigureAwait(false);
        Assert.Equal(0, backup.ExitCode);
        var archive = await _postgres.ExecAsync(["pg_restore", "--list", "/tmp/platform-before-migration.dump"], token).ConfigureAwait(false);
        Assert.Equal(0, archive.ExitCode);

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(ConnectionSettings).Build();
        var provider = new ServiceCollection().AddSingleton<IConfiguration>(configuration)
            .AddPlatform().BuildServiceProvider();
        await using (provider.ConfigureAwait(false))
        {
            var scope = provider.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                await scope.ServiceProvider.GetRequiredService<PlatformDbContext>().Database.MigrateAsync(token).ConfigureAwait(false);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Task.WhenAll(_broker.DisposeAsync().AsTask(), _valkey.DisposeAsync().AsTask(), _postgres.DisposeAsync().AsTask()).ConfigureAwait(false);
    }
}
