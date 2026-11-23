using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using AriadnevFeed.Infrastructure.Platform;
using AriadnevFeed.Tests.Support;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;
using Testcontainers.Redis;
using Xunit;

namespace AriadnevFeed.Api.IntegrationTests;

public sealed class ApiHealthTests(PlatformContainers platform) : IClassFixture<PlatformContainers>
{
    [Fact]
    public async Task ServesHealthyRootAndNegotiatesBothRepresentations()
    {
        var token = TestContext.Current.CancellationToken;
        await using var factory = new WebApplicationFactory<ApiHost>().WithWebHostBuilder(host =>
            host.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(platform.ConnectionSettings)));
        using var client = factory.CreateClient();

        using var health = await client.GetAsync("/v1/health", token);
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        Assert.Equal("Healthy", await health.Content.ReadAsStringAsync(token));

        using var alive = await client.GetAsync("/v1/alive", token);
        Assert.Equal(HttpStatusCode.OK, alive.StatusCode);
        Assert.Equal("Healthy", await alive.Content.ReadAsStringAsync(token));

        using var ready = await client.GetAsync("/v1/health/ready", token);
        Assert.Equal(HttpStatusCode.NotFound, ready.StatusCode);

        foreach (var mediaType in new[] { "application/prs.hal-forms+json", "application/hal+json" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/v1");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(mediaType));
            using var response = await client.SendAsync(request, token);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(mediaType, response.Content.Headers.ContentType?.MediaType);
            using var resource = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            Assert.Equal("/v1", resource.RootElement.GetProperty("_links").GetProperty("self").GetProperty("href").GetString());
        }

        using var unacceptable = new HttpRequestMessage(HttpMethod.Get, "/v1");
        unacceptable.Headers.Accept.ParseAdd("application/xml");
        using var problem = await client.SendAsync(unacceptable, token);
        Assert.Equal(HttpStatusCode.NotAcceptable, problem.StatusCode);
        Assert.Equal("application/problem+json", problem.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task PublicLivenessStaysHealthyAndManagementReadinessReportsDependencyStateWithoutLeaks()
    {
        var token = TestContext.Current.CancellationToken;
        await using var isolated = new IsolatedPlatform();
        await isolated.InitializeAsync(token);

        var publicPort = AllocateLoopbackPort();
        var managementPort = AllocateLoopbackPort();
        await using var factory = CreateKestrelFactory(isolated.ConnectionSettings, publicPort, managementPort);
        using var http = new HttpClient();

        var publicBase = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{publicPort}");
        var managementBase = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{managementPort}");

        using (var publicReady = await http.GetAsync(new Uri($"{publicBase}/v1/health/ready"), token))
        {
            Assert.Equal(HttpStatusCode.NotFound, publicReady.StatusCode);
        }

        using (var forgedRequest = new HttpRequestMessage(HttpMethod.Get, new Uri($"{publicBase}/v1/health/ready")))
        {
            forgedRequest.Headers.Host = string.Create(CultureInfo.InvariantCulture, $"127.0.0.1:{managementPort}");
            using var forgedReady = await http.SendAsync(forgedRequest, token);
            Assert.Equal(HttpStatusCode.NotFound, forgedReady.StatusCode);
        }

        using (var readyHealthy = await http.GetAsync(new Uri($"{managementBase}/v1/health/ready"), token))
        {
            Assert.Equal(HttpStatusCode.OK, readyHealthy.StatusCode);
            Assert.Equal("application/json", readyHealthy.Content.Headers.ContentType?.MediaType);
            using var document = JsonDocument.Parse(await readyHealthy.Content.ReadAsStringAsync(token));
            AssertReadinessShape(document.RootElement, "Healthy", postgres: "Healthy", valkey: "Healthy", rabbitmq: "Healthy");
        }

        await isolated.StopPostgresAsync(token);

        await AssertLivenessHealthyAsync(http, $"{publicBase}/v1/health", token);
        await AssertLivenessHealthyAsync(http, $"{publicBase}/v1/alive", token);

        // Wait past the 5-second readiness cache window so the probe re-checks PostgreSQL.
        await Task.Delay(TimeSpan.FromSeconds(5.2), token);

        using (var readyUnhealthy = await http.GetAsync(new Uri($"{managementBase}/v1/health/ready"), token))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, readyUnhealthy.StatusCode);
            var body = await readyUnhealthy.Content.ReadAsStringAsync(token);
            using var document = JsonDocument.Parse(body);
            AssertReadinessShape(document.RootElement, "Unhealthy", postgres: "Unhealthy", valkey: "Healthy", rabbitmq: "Healthy");
            Assert.DoesNotContain("Exception", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Npgsql", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Password", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Host=", body, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task RepeatedReadinessChecksDoNotGrowBrokerConnections()
    {
        var token = TestContext.Current.CancellationToken;
        await using var isolated = new IsolatedPlatform();
        await isolated.InitializeAsync(token);

        var publicPort = AllocateLoopbackPort();
        var managementPort = AllocateLoopbackPort();
        await using var factory = CreateKestrelFactory(isolated.ConnectionSettings, publicPort, managementPort);
        using var http = new HttpClient();

        var publicBase = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{publicPort}");
        var managementBase = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{managementPort}");

        for (var i = 0; i < 20; i++)
        {
            using var liveness = await http.GetAsync(new Uri($"{publicBase}/v1/health"), token);
            Assert.Equal(HttpStatusCode.OK, liveness.StatusCode);
        }

        using (var warmup = await http.GetAsync(new Uri($"{managementBase}/v1/health/ready"), token))
        {
            Assert.Equal(HttpStatusCode.OK, warmup.StatusCode);
        }

        var createdBefore = await isolated.WaitForBrokerConnectionsCreatedAtLeastAsync(1, token);
        var connectionsBefore = await isolated.GetBrokerConnectionCountAsync(token);
        Assert.Equal(1L, createdBefore);
        Assert.Equal(1, connectionsBefore);

        for (var i = 0; i < 20; i++)
        {
            using var response = await http.GetAsync(new Uri($"{managementBase}/v1/health/ready"), token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        // Wait past the 5-second cache TTL and probe again to verify BrokerConnection reuse on cache miss.
        await Task.Delay(TimeSpan.FromSeconds(5.2), token);
        using (var postCache = await http.GetAsync(new Uri($"{managementBase}/v1/health/ready"), token))
        {
            Assert.Equal(HttpStatusCode.OK, postCache.StatusCode);
        }

        // Allow RabbitMQ management statistics interval (5s) to flush.
        await Task.Delay(TimeSpan.FromSeconds(5.5), token);
        var connectionsAfter = await isolated.GetBrokerConnectionCountAsync(token);
        var createdAfter = await isolated.GetBrokerConnectionsCreatedAsync(token);

        Assert.Equal(1, connectionsAfter);
        Assert.Equal(createdBefore, createdAfter);
    }

    [Fact]
    public async Task ManagementPortWithoutPublicListenerFailsFastAtStartup()
    {
        var managementPort = AllocateLoopbackPort();
        var settings = new Dictionary<string, string?>(platform.ConnectionSettings, StringComparer.Ordinal)
        {
            ["ManagementPort"] = managementPort.ToString(CultureInfo.InvariantCulture),
            ["urls"] = string.Empty,
            ["http_ports"] = string.Empty,
            ["https_ports"] = string.Empty,
        };

        await using var factory = new WebApplicationFactory<ApiHost>().WithWebHostBuilder(host =>
            host.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings)));

        var error = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());
        Assert.Contains("ManagementPort", error.Message, StringComparison.Ordinal);
        Assert.Contains("urls", error.Message, StringComparison.Ordinal);
        Assert.Contains("ASPNETCORE_URLS", error.Message, StringComparison.Ordinal);
        Assert.Contains("http_ports", error.Message, StringComparison.Ordinal);
        Assert.Contains("https_ports", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ManagementPortWithHttpsPortsPreservesPublicHttpsListener()
    {
        var token = TestContext.Current.CancellationToken;
        var httpsPort = AllocateLoopbackPort();
        var managementPort = AllocateLoopbackPort();
        using var serverCert = CreateEphemeralLoopbackCertificate();

        var settings = new Dictionary<string, string?>(platform.ConnectionSettings, StringComparer.Ordinal)
        {
            ["ManagementPort"] = managementPort.ToString(CultureInfo.InvariantCulture),
            ["urls"] = string.Empty,
            ["http_ports"] = string.Empty,
            ["https_ports"] = httpsPort.ToString(CultureInfo.InvariantCulture),
        };

        await using var factory = new WebApplicationFactory<ApiHost>().WithWebHostBuilder(host =>
        {
            host.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
            host.ConfigureServices(services =>
                services.Configure<KestrelServerOptions>(kestrel =>
                    kestrel.ConfigureHttpsDefaults(https => https.ServerCertificate = serverCert)));
        });
        factory.UseKestrel();
        factory.StartServer();

        var addresses = factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses;
        Assert.NotNull(addresses);
        Assert.Contains(addresses, address =>
            address.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
            address.EndsWith(string.Create(CultureInfo.InvariantCulture, $":{httpsPort}"), StringComparison.Ordinal));
        Assert.Contains(addresses, address =>
            string.Equals(address, string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{managementPort}"), StringComparison.OrdinalIgnoreCase));

        using var handler = CreateTrustedHttpsHandler(serverCert);
        using var httpsClient = new HttpClient(handler);
        using var httpClient = new HttpClient();

        var publicHttpsBase = string.Create(CultureInfo.InvariantCulture, $"https://127.0.0.1:{httpsPort}");
        var managementBase = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{managementPort}");

        await AssertLivenessHealthyAsync(httpsClient, $"{publicHttpsBase}/v1/health", token);

        using (var publicReady = await httpsClient.GetAsync(new Uri($"{publicHttpsBase}/v1/health/ready"), token))
        {
            Assert.Equal(HttpStatusCode.NotFound, publicReady.StatusCode);
        }

        using (var managementReady = await httpClient.GetAsync(new Uri($"{managementBase}/v1/health/ready"), token))
        {
            Assert.Equal(HttpStatusCode.OK, managementReady.StatusCode);
        }
    }

    private static SocketsHttpHandler CreateTrustedHttpsHandler(X509Certificate2 trustedCertificate)
    {
        var policy = new X509ChainPolicy
        {
            RevocationMode = X509RevocationMode.NoCheck,
            TrustMode = X509ChainTrustMode.CustomRootTrust,
        };
        policy.CustomTrustStore.Add(trustedCertificate);
        return new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                CertificateChainPolicy = policy,
            },
        };
    }

    private static X509Certificate2 CreateEphemeralLoopbackCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(certificateAuthority: true, hasPathLengthConstraint: false, pathLengthConstraint: 0, critical: true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment | X509KeyUsageFlags.KeyCertSign, critical: true));
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        san.AddDnsName("localhost");
        request.CertificateExtensions.Add(san.Build());
        using var ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        return X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), password: null);
    }

    private static WebApplicationFactory<ApiHost> CreateKestrelFactory(
        IReadOnlyDictionary<string, string?> connectionSettings,
        int publicPort,
        int managementPort)
    {
        var settings = new Dictionary<string, string?>(connectionSettings, StringComparer.Ordinal)
        {
            ["urls"] = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{publicPort}"),
            ["ManagementPort"] = managementPort.ToString(CultureInfo.InvariantCulture),
        };
        var factory = new WebApplicationFactory<ApiHost>().WithWebHostBuilder(host =>
            host.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings)));
        factory.UseKestrel();
        factory.StartServer();
        return factory;
    }

    private static async Task AssertLivenessHealthyAsync(HttpClient http, string url, CancellationToken token)
    {
        using var response = await http.GetAsync(new Uri(url), token).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Healthy", await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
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
        private readonly string _brokerPassword = Guid.NewGuid().ToString("N");
        private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("pgvector/pgvector:0.8.7-pg18")
            .WithDatabase("platform")
            .WithPassword(Guid.NewGuid().ToString("N"))
            .Build();
        private readonly RedisContainer _valkey = new RedisBuilder("valkey/valkey:9.2.0").Build();
        private readonly RabbitMqContainer _broker;

        public IsolatedPlatform()
        {
            _broker = new RabbitMqBuilder("rabbitmq:4.3.7-management")
                .WithPassword(_brokerPassword)
                .WithPortBinding(15672, true)
                .Build();
        }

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

        public async Task<int> GetBrokerConnectionCountAsync(CancellationToken token)
        {
            using var document = await GetManagementJsonAsync("/api/connections", token).ConfigureAwait(false);
            return document.RootElement.GetArrayLength();
        }

        public async Task<long> WaitForBrokerConnectionsCreatedAtLeastAsync(long minimum, CancellationToken token)
        {
            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            while (true)
            {
                var count = await GetBrokerConnectionsCreatedAsync(token).ConfigureAwait(false);
                if (count >= minimum || DateTimeOffset.UtcNow >= deadline)
                {
                    return count;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(250), token).ConfigureAwait(false);
            }
        }

        public async Task<long> GetBrokerConnectionsCreatedAsync(CancellationToken token)
        {
            using var document = await GetManagementJsonAsync("/api/overview", token).ConfigureAwait(false);
            if (document.RootElement.TryGetProperty("churn_rates", out var churn) &&
                churn.TryGetProperty("connection_created", out var created))
            {
                return created.GetInt64();
            }

            return 0;
        }

        private async Task<JsonDocument> GetManagementJsonAsync(string path, CancellationToken token)
        {
            using var http = new HttpClient();
            var brokerUri = new Uri(_broker.GetConnectionString());
            var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes(Uri.UnescapeDataString(brokerUri.UserInfo)));
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
            var url = new Uri($"http://{_broker.Hostname}:{_broker.GetMappedPublicPort(15672)}{path}");
            using var response = await http.GetAsync(url, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var payload = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            return JsonDocument.Parse(payload);
        }

        public async ValueTask DisposeAsync()
        {
            await Task.WhenAll(
                _broker.DisposeAsync().AsTask(),
                _valkey.DisposeAsync().AsTask(),
                _postgres.DisposeAsync().AsTask()).ConfigureAwait(false);
        }
    }
}
