using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using AriadnevFeed.Contracts.Ingestion.V1;
using AriadnevFeed.Infrastructure.Platform;
using AriadnevFeed.Ingestion.IntegrationTests.Feed;
using AriadnevFeed.Tests.Support;
using Grpc.Health.V1;
using Grpc.Net.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;
using Testcontainers.Redis;
using Xunit;

namespace AriadnevFeed.Ingestion.IntegrationTests;

public sealed class HealthTests(PlatformContainers platform) : IClassFixture<PlatformContainers>
{
    [Fact]
    public async Task ServesReadinessOnHealthPortAndKeepsGrpcStatusWorking()
    {
        var token = TestContext.Current.CancellationToken;
        var grpcPort = AllocateLoopbackPort();
        var healthPort = AllocateLoopbackPort();

        var settings = new Dictionary<string, string?>(platform.ConnectionSettings, StringComparer.Ordinal)
        {
            ["GrpcPort"] = grpcPort.ToString(CultureInfo.InvariantCulture),
            ["HealthPort"] = healthPort.ToString(CultureInfo.InvariantCulture),
        };

        await using var host = IngestionHost.Build([], builder =>
        {
            builder.Configuration.AddInMemoryCollection(settings);
            builder.Services.DisableBackgroundPolling();
        });
        await host.StartAsync(token);

        var healthBase = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{healthPort}");
        using var http = new HttpClient();

        using (var liveness = await http.GetAsync(new Uri($"{healthBase}/v1/health"), token))
        {
            Assert.Equal(HttpStatusCode.OK, liveness.StatusCode);
            Assert.Equal("Healthy", await liveness.Content.ReadAsStringAsync(token));
        }

        using (var alive = await http.GetAsync(new Uri($"{healthBase}/v1/alive"), token))
        {
            Assert.Equal(HttpStatusCode.OK, alive.StatusCode);
            Assert.Equal("Healthy", await alive.Content.ReadAsStringAsync(token));
        }

        using (var readiness = await http.GetAsync(new Uri($"{healthBase}/v1/health/ready"), token))
        {
            Assert.Equal(HttpStatusCode.OK, readiness.StatusCode);
            Assert.Equal("application/json", readiness.Content.Headers.ContentType?.MediaType);
            using var document = JsonDocument.Parse(await readiness.Content.ReadAsStringAsync(token));
            AssertReadinessShape(document.RootElement, "Healthy", postgres: "Healthy", valkey: "Healthy", rabbitmq: "Healthy");
        }

        using var grpc = GrpcChannel.ForAddress(string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{grpcPort}"));
        var grpcHealth = new Health.HealthClient(grpc);
        Assert.Equal(HealthCheckResponse.Types.ServingStatus.Serving,
            (await grpcHealth.CheckAsync(new HealthCheckRequest(), cancellationToken: token)).Status);
        var grpcStatus = new IngestionStatus.IngestionStatusClient(grpc);
        Assert.Equal("ready", (await grpcStatus.GetStatusAsync(new GetStatusRequest(), cancellationToken: token)).Status);

        using var grpcHttp = new HttpClient();
        using (var grpcReadyRequest = new HttpRequestMessage(HttpMethod.Get, new Uri(string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{grpcPort}/v1/health/ready")))
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        })
        {
            using var grpcReadyResponse = await grpcHttp.SendAsync(grpcReadyRequest, token);
            Assert.Equal(HttpStatusCode.NotFound, grpcReadyResponse.StatusCode);
        }

        await host.StopAsync(token);
    }

    [Fact]
    public async Task KeepsLivenessHealthyAndMarksReadinessUnhealthyWhenPostgresStops()
    {
        var token = TestContext.Current.CancellationToken;
        await using var isolated = new IsolatedPlatform();
        await isolated.InitializeAsync(token);

        var grpcPort = AllocateLoopbackPort();
        var healthPort = AllocateLoopbackPort();
        var settings = new Dictionary<string, string?>(isolated.ConnectionSettings, StringComparer.Ordinal)
        {
            ["GrpcPort"] = grpcPort.ToString(CultureInfo.InvariantCulture),
            ["HealthPort"] = healthPort.ToString(CultureInfo.InvariantCulture),
        };

        await using var host = IngestionHost.Build([], builder =>
        {
            builder.Configuration.AddInMemoryCollection(settings);
            builder.Services.DisableBackgroundPolling();
        });
        await host.StartAsync(token);

        var healthBase = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{healthPort}");
        using var http = new HttpClient();

        await isolated.StopPostgresAsync(token);

        using (var liveness = await http.GetAsync(new Uri($"{healthBase}/v1/health"), token))
        {
            Assert.Equal(HttpStatusCode.OK, liveness.StatusCode);
            Assert.Equal("Healthy", await liveness.Content.ReadAsStringAsync(token));
        }

        using (var readiness = await http.GetAsync(new Uri($"{healthBase}/v1/health/ready"), token))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, readiness.StatusCode);
            var body = await readiness.Content.ReadAsStringAsync(token);
            using var document = JsonDocument.Parse(body);
            AssertReadinessShape(document.RootElement, "Unhealthy", postgres: "Unhealthy", valkey: "Healthy", rabbitmq: "Healthy");
            Assert.DoesNotContain("Exception", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Npgsql", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Password", body, StringComparison.OrdinalIgnoreCase);
        }

        using var grpc = GrpcChannel.ForAddress(string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{grpcPort}"));
        var grpcStatus = new IngestionStatus.IngestionStatusClient(grpc);
        Assert.Equal("unavailable", (await grpcStatus.GetStatusAsync(new GetStatusRequest(), cancellationToken: token)).Status);

        await host.StopAsync(token);
    }

    private static int AllocateLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static void AssertReadinessShape(
        JsonElement root,
        string expectedStatus,
        string postgres,
        string valkey,
        string rabbitmq)
    {
        var topLevelProperties = root.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["checks", "status"], topLevelProperties);
        Assert.Equal(expectedStatus, root.GetProperty("status").GetString());

        var checks = root.GetProperty("checks");
        var checkNames = checks.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["postgres", "rabbitmq", "valkey"], checkNames);
        Assert.Equal(postgres, checks.GetProperty("postgres").GetString());
        Assert.Equal(valkey, checks.GetProperty("valkey").GetString());
        Assert.Equal(rabbitmq, checks.GetProperty("rabbitmq").GetString());
    }

    private sealed class IsolatedPlatform : IAsyncDisposable
    {
        private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("pgvector/pgvector:0.8.7-pg18")
            .WithDatabase("platform")
            .WithPassword(Guid.NewGuid().ToString("N"))
            .Build();
        private readonly RedisContainer _valkey = new RedisBuilder("valkey/valkey:9.2.0").Build();
        private readonly RabbitMqContainer _broker = new RabbitMqBuilder("rabbitmq:4.3.7-management")
            .WithPassword(Guid.NewGuid().ToString("N"))
            .Build();

        public IReadOnlyDictionary<string, string?> ConnectionSettings => new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["ConnectionStrings:platform"] = _postgres.GetConnectionString(),
            ["ConnectionStrings:valkey"] = _valkey.GetConnectionString(),
            ["ConnectionStrings:broker"] = _broker.GetConnectionString(),
        };

        public async Task InitializeAsync(CancellationToken token)
        {
            await Task.WhenAll(_postgres.StartAsync(token), _valkey.StartAsync(token), _broker.StartAsync(token)).ConfigureAwait(false);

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

        public Task StopPostgresAsync(CancellationToken token) => _postgres.StopAsync(token);

        public async ValueTask DisposeAsync()
        {
            await Task.WhenAll(
                _broker.DisposeAsync().AsTask(),
                _valkey.DisposeAsync().AsTask(),
                _postgres.DisposeAsync().AsTask()).ConfigureAwait(false);
        }
    }
}
