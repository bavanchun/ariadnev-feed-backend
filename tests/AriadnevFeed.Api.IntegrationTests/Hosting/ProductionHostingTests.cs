using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using AriadnevFeed.Api.Identity;
using AriadnevFeed.ServiceDefaults;
using AriadnevFeed.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AriadnevFeed.Api.IntegrationTests.Hosting;

public sealed class ProductionHostingTests(PlatformContainers platform) : IClassFixture<PlatformContainers>
{
    private const string PublicHost = "feed-api.ariadnev.com";
    private const string ExpectedIssuer = "https://feed-api.ariadnev.com/v1/";

    [Fact]
    public async Task TrustedProxyForwardedProtoSetsHttpsIssuerAndAllowsAuthorizeInProduction()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await ProductionApiHost.StartAsync(
            platform,
            trustedProxyCidrs: ["127.0.0.1/32"],
            allowedHosts: $"{PublicHost};localhost",
            cancellationToken: token);

        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false });
        using var discoveryRequest = new HttpRequestMessage(HttpMethod.Get, new Uri($"{host.PublicBaseUrl}/v1/.well-known/openid-configuration"));
        discoveryRequest.Headers.Host = PublicHost;
        discoveryRequest.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
        discoveryRequest.Headers.TryAddWithoutValidation("X-Forwarded-For", "198.51.100.1, 203.0.113.42");
        discoveryRequest.Headers.TryAddWithoutValidation("X-Forwarded-Host", "evil.example");

        using (var discoveryResponse = await http.SendAsync(discoveryRequest, token))
        {
            Assert.Equal(HttpStatusCode.OK, discoveryResponse.StatusCode);
            using var document = JsonDocument.Parse(await discoveryResponse.Content.ReadAsStringAsync(token));
            Assert.Equal(ExpectedIssuer, document.RootElement.GetProperty("issuer").GetString());
            Assert.Equal(
                $"{ExpectedIssuer}connect/authorize",
                document.RootElement.GetProperty("authorization_endpoint").GetString());
            Assert.Equal(
                $"{ExpectedIssuer}connect/token",
                document.RootElement.GetProperty("token_endpoint").GetString());
        }

        using var authorizeRequest = BuildAuthorizeRequest(host.PublicBaseUrl);
        authorizeRequest.Headers.Host = PublicHost;
        authorizeRequest.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");

        using (var authorizeResponse = await http.SendAsync(authorizeRequest, token))
        {
            // GitHub credentials are omitted in this fixture, so reaching the 503 handler proves
            // OpenIddict accepted the request as HTTPS rather than rejecting it with 400.
            Assert.Equal(HttpStatusCode.ServiceUnavailable, authorizeResponse.StatusCode);
        }

        using var contextRequest = new HttpRequestMessage(HttpMethod.Get, new Uri($"{host.PublicBaseUrl}/_test/request-context"));
        contextRequest.Headers.Host = PublicHost;
        contextRequest.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
        contextRequest.Headers.TryAddWithoutValidation("X-Forwarded-For", "198.51.100.1, 203.0.113.42");
        contextRequest.Headers.TryAddWithoutValidation("X-Forwarded-Host", "evil.example");

        using (var contextResponse = await http.SendAsync(contextRequest, token))
        {
            Assert.Equal(HttpStatusCode.OK, contextResponse.StatusCode);
            using var contextDocument = JsonDocument.Parse(await contextResponse.Content.ReadAsStringAsync(token));
            Assert.Equal("https", contextDocument.RootElement.GetProperty("scheme").GetString());
            Assert.Equal(PublicHost, contextDocument.RootElement.GetProperty("host").GetString());
            Assert.Equal("203.0.113.42", contextDocument.RootElement.GetProperty("remoteIp").GetString());
        }
    }

    [Fact]
    public async Task UntrustedProxyHeadersAreIgnoredAndOpenIddictRejectsAuthorizeOverHttp()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await ProductionApiHost.StartAsync(
            platform,
            trustedProxyCidrs: ["10.200.0.1/32"],
            allowedHosts: $"{PublicHost};localhost",
            cancellationToken: token);

        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false });
        using var contextRequest = new HttpRequestMessage(HttpMethod.Get, new Uri($"{host.PublicBaseUrl}/_test/request-context"));
        contextRequest.Headers.Host = PublicHost;
        contextRequest.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
        contextRequest.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.50");

        using (var contextResponse = await http.SendAsync(contextRequest, token))
        {
            Assert.Equal(HttpStatusCode.OK, contextResponse.StatusCode);
            using var contextDocument = JsonDocument.Parse(await contextResponse.Content.ReadAsStringAsync(token));
            Assert.Equal("http", contextDocument.RootElement.GetProperty("scheme").GetString());
            Assert.Equal("127.0.0.1", contextDocument.RootElement.GetProperty("remoteIp").GetString());
        }

        using var authorizeRequest = BuildAuthorizeRequest(host.PublicBaseUrl);
        authorizeRequest.Headers.Host = PublicHost;
        authorizeRequest.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");

        using (var authorizeResponse = await http.SendAsync(authorizeRequest, token))
        {
            Assert.Equal(HttpStatusCode.BadRequest, authorizeResponse.StatusCode);
            var body = await authorizeResponse.Content.ReadAsStringAsync(token);
            Assert.Contains("HTTPS", body, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task HostFilteringRejectsUnknownHostsAndAcceptsLocalhostManagementReadiness()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await ProductionApiHost.StartAsync(
            platform,
            trustedProxyCidrs: ["127.0.0.1/32"],
            allowedHosts: $"{PublicHost};localhost",
            cancellationToken: token);

        using var http = new HttpClient();

        using (var evilHostRequest = new HttpRequestMessage(HttpMethod.Get, new Uri($"{host.PublicBaseUrl}/v1/health")))
        {
            evilHostRequest.Headers.Host = "evil.example";
            using var evilResponse = await http.SendAsync(evilHostRequest, token);
            Assert.Equal(HttpStatusCode.BadRequest, evilResponse.StatusCode);
        }

        using (var loopbackIpReadyRequest = new HttpRequestMessage(HttpMethod.Get, new Uri($"{host.ManagementBaseUrl}/v1/health/ready")))
        {
            loopbackIpReadyRequest.Headers.Host = string.Create(CultureInfo.InvariantCulture, $"127.0.0.1:{host.ManagementPort}");
            using var ipReadyResponse = await http.SendAsync(loopbackIpReadyRequest, token);
            Assert.Equal(HttpStatusCode.BadRequest, ipReadyResponse.StatusCode);
        }

        using (var localhostReadyRequest = new HttpRequestMessage(HttpMethod.Get, new Uri($"http://localhost:{host.ManagementPort}/v1/health/ready")))
        {
            using var localhostReadyResponse = await http.SendAsync(localhostReadyRequest, token);
            Assert.Equal(HttpStatusCode.OK, localhostReadyResponse.StatusCode);
        }

        var probeExitCode = await HealthProbe.RunAsync(
            ["--health-probe", $"http://localhost:{host.ManagementPort}/v1/health/ready"],
            cancellationToken: token);
        Assert.Equal(0, probeExitCode);
    }

    [Theory]
    [InlineData("Hosting:TrustedProxyNetworks:0", "not-a-cidr")]
    [InlineData("Hosting:TrustedProxyNetworks", "10.130.250.10/32")]
    public async Task InvalidTrustedProxyNetworkFailsStartup(string configKey, string configValue)
    {
        using var certs = EphemeralProductionCertificates.Create();
        var settings = new Dictionary<string, string?>(platform.ConnectionSettings, StringComparer.Ordinal)
        {
            ["urls"] = "http://127.0.0.1:0",
            ["Identity:Issuer"] = ExpectedIssuer,
            ["Identity:SigningCertificate:Path"] = certs.SigningPath,
            ["Identity:SigningCertificate:Password"] = certs.Password,
            ["Identity:EncryptionCertificate:Path"] = certs.EncryptionPath,
            ["Identity:EncryptionCertificate:Password"] = certs.Password,
            ["Identity:Clients:Web:ClientSecret"] = "test-prod-web-secret",
            [configKey] = configValue,
        };

        await using var factory = new WebApplicationFactory<ApiHost>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
        });

        var exception = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());
        Assert.Contains("Hosting:TrustedProxyNetworks", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DevelopmentAdminListFailsStartupInProduction()
    {
        using var certs = EphemeralProductionCertificates.Create();
        var settings = new Dictionary<string, string?>(platform.ConnectionSettings, StringComparer.Ordinal)
        {
            ["urls"] = "http://127.0.0.1:0",
            ["Identity:Issuer"] = ExpectedIssuer,
            ["Identity:SigningCertificate:Path"] = certs.SigningPath,
            ["Identity:SigningCertificate:Password"] = certs.Password,
            ["Identity:EncryptionCertificate:Path"] = certs.EncryptionPath,
            ["Identity:EncryptionCertificate:Password"] = certs.Password,
            ["Identity:Clients:Web:ClientSecret"] = "test-prod-web-secret",
            [IdentityOptions.DevelopmentAdminGitHubIdsKey + ":0"] = "900002",
        };

        await using var factory = new WebApplicationFactory<ApiHost>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
        });

        var exception = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());
        Assert.Contains(IdentityOptions.DevelopmentAdminGitHubIdsKey, exception.Message, StringComparison.Ordinal);
        Assert.Contains("only allowed in the Development environment", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HealthProbeReturnsExpectedExitCodesAndWorksViaCliEntryPoint()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await ProductionApiHost.StartAsync(
            platform,
            trustedProxyCidrs: ["127.0.0.1/32"],
            allowedHosts: $"{PublicHost};localhost",
            cancellationToken: token);

        Assert.Equal(0, await HealthProbe.RunAsync(
            ["--health-probe", $"http://localhost:{host.ManagementPort}/v1/health/ready"],
            cancellationToken: token));
        Assert.Equal(1, await HealthProbe.RunAsync(
            ["--health-probe", $"http://localhost:{host.PublicPort}/v1/health/ready"],
            cancellationToken: token));

        var closedPort = AllocateLoopbackPort();
        Assert.Equal(1, await HealthProbe.RunAsync(
            ["--health-probe", $"http://localhost:{closedPort}/v1/health/ready"],
            cancellationToken: token));

        using var slowHandler = new DelayedHandler(TimeSpan.FromSeconds(5));
        Assert.Equal(1, await HealthProbe.RunAsync(
            ["--health-probe", $"http://localhost:{host.ManagementPort}/v1/health/ready"],
            slowHandler,
            token));

        Assert.Equal(2, await HealthProbe.RunAsync(["--health-probe"], cancellationToken: token));
        Assert.Equal(2, await HealthProbe.RunAsync(["--health-probe", $"http://localhost:{host.ManagementPort}/v1/health/ready", "extra"], cancellationToken: token));
        Assert.Equal(2, await HealthProbe.RunAsync(["--health-probe", "https://localhost:8081/v1/health/ready"], cancellationToken: token));
        Assert.Equal(2, await HealthProbe.RunAsync(["--health-probe", "http://example.com:8081/v1/health/ready"], cancellationToken: token));
        Assert.Equal(2, await HealthProbe.RunAsync(["--health-probe", "http://localhost/v1/health/ready"], cancellationToken: token));
        Assert.Equal(2, await HealthProbe.RunAsync(["--health-probe", "http://user@localhost:8081/v1/health/ready"], cancellationToken: token));
        Assert.Equal(2, await HealthProbe.RunAsync(["--health-probe", "http://localhost:8081/v1/health/ready#frag"], cancellationToken: token));
        Assert.Equal(1, await HealthProbe.RunAsync(
            ["--health-probe", $"http://127.0.0.1:{host.ManagementPort}/v1/health/ready"],
            cancellationToken: token));

        // Prove the API executable handles --health-probe before building the host (even with no DB config).
        var apiAssemblyPath = typeof(ApiHost).Assembly.Location;
        using var process = Process.Start(new ProcessStartInfo("dotnet")
        {
            ArgumentList = { apiAssemblyPath, "--health-probe", $"http://localhost:{host.ManagementPort}/v1/health/ready" },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        })!;
        var stdoutTask = process.StandardOutput.ReadToEndAsync(token);
        var stderrTask = process.StandardError.ReadToEndAsync(token);
        await process.WaitForExitAsync(token);
        Assert.Equal(0, process.ExitCode);
        Assert.Equal(string.Empty, await stdoutTask);
        Assert.Equal(string.Empty, await stderrTask);
    }

    private static HttpRequestMessage BuildAuthorizeRequest(string baseUrl)
    {
        var query = QueryString.Create(
        [
            new KeyValuePair<string, string?>("client_id", "ariadnev-feed-web"),
            new KeyValuePair<string, string?>("redirect_uri", "https://feed.ariadnev.com/auth/callback"),
            new KeyValuePair<string, string?>("response_type", "code"),
            new KeyValuePair<string, string?>("scope", "openid profile offline_access api"),
            new KeyValuePair<string, string?>("code_challenge", "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM"),
            new KeyValuePair<string, string?>("code_challenge_method", "S256"),
        ]);
        return new HttpRequestMessage(HttpMethod.Get, new Uri($"{baseUrl}/v1/connect/authorize{query.ToUriComponent()}"));
    }

    private static int AllocateLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private sealed class DelayedHandler(TimeSpan delay) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class ProductionApiHost : IAsyncDisposable
    {
        private readonly WebApplicationFactory<ApiHost> _factory;
        private readonly EphemeralProductionCertificates _certificates;

        private ProductionApiHost(
            WebApplicationFactory<ApiHost> factory,
            EphemeralProductionCertificates certificates,
            int publicPort,
            int managementPort)
        {
            _factory = factory;
            _certificates = certificates;
            PublicPort = publicPort;
            ManagementPort = managementPort;
        }

        public int PublicPort { get; }

        public int ManagementPort { get; }

        public string PublicBaseUrl => string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{PublicPort}");

        public string ManagementBaseUrl => string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{ManagementPort}");

        public static Task<ProductionApiHost> StartAsync(
            PlatformContainers platform,
            IReadOnlyList<string> trustedProxyCidrs,
            string allowedHosts,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var certificates = EphemeralProductionCertificates.Create();
            var publicPort = AllocateLoopbackPort();
            var managementPort = AllocateLoopbackPort();

            var settings = new Dictionary<string, string?>(platform.ConnectionSettings, StringComparer.Ordinal)
            {
                ["urls"] = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{publicPort}"),
                ["ManagementPort"] = managementPort.ToString(CultureInfo.InvariantCulture),
                ["ManagementHost"] = "127.0.0.1",
                ["AllowedHosts"] = allowedHosts,
                ["Identity:Issuer"] = ExpectedIssuer,
                ["Identity:SigningCertificates:0:Path"] = certificates.SigningPath,
                ["Identity:SigningCertificates:0:Password"] = certificates.Password,
                ["Identity:EncryptionCertificates:0:Path"] = certificates.EncryptionPath,
                ["Identity:EncryptionCertificates:0:Password"] = certificates.Password,
                ["Identity:DataProtectionCertificates:0:Path"] = certificates.DataProtectionPath,
                ["Identity:DataProtectionCertificates:0:Password"] = certificates.Password,
                ["Identity:Clients:Web:ClientSecret"] = "test-prod-web-secret",
            };

            for (var index = 0; index < trustedProxyCidrs.Count; index++)
            {
                settings[string.Create(CultureInfo.InvariantCulture, $"Hosting:TrustedProxyNetworks:{index}")] = trustedProxyCidrs[index];
            }

            var factory = new WebApplicationFactory<ApiHost>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Production");
                foreach (var pair in settings)
                {
                    builder.UseSetting(pair.Key, pair.Value);
                }

                builder.ConfigureServices(services =>
                    services.AddSingleton<IStartupFilter>(new RequestContextProbeStartupFilter()));
            });
            factory.UseKestrel();
            factory.StartServer();

            return Task.FromResult(new ProductionApiHost(factory, certificates, publicPort, managementPort));
        }

        public async ValueTask DisposeAsync()
        {
            await _factory.DisposeAsync().ConfigureAwait(false);
            _certificates.Dispose();
        }
    }

    private sealed class RequestContextProbeStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) =>
            app =>
            {
                next(app);
                app.Map("/_test/request-context", branch =>
                    branch.Run(static async context =>
                    {
                        context.Response.ContentType = "application/json";
                        await JsonSerializer.SerializeAsync(
                            context.Response.Body,
                            new
                            {
                                scheme = context.Request.Scheme,
                                host = context.Request.Host.Value,
                                remoteIp = context.Connection.RemoteIpAddress?.ToString(),
                            },
                            cancellationToken: context.RequestAborted).ConfigureAwait(false);
                    }));
            };
    }

    private sealed class EphemeralProductionCertificates : IDisposable
    {
        private readonly string _directory;

        private EphemeralProductionCertificates(
            string directory,
            string signingPath,
            string encryptionPath,
            string dataProtectionPath,
            string password)
        {
            _directory = directory;
            SigningPath = signingPath;
            EncryptionPath = encryptionPath;
            DataProtectionPath = dataProtectionPath;
            Password = password;
        }

        public string SigningPath { get; }

        public string EncryptionPath { get; }

        public string DataProtectionPath { get; }

        public string Password { get; }

        public static EphemeralProductionCertificates Create()
        {
            var directory = Path.Combine(Path.GetTempPath(), "ariadnev-hosting-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var password = Guid.NewGuid().ToString("N");
            var signingPath = Path.Combine(directory, "signing.pfx");
            var encryptionPath = Path.Combine(directory, "encryption.pfx");
            var dataProtectionPath = Path.Combine(directory, "dp.pfx");

            WriteSelfSignedCertificate(signingPath, "CN=AriadnevFeed Test Signing", X509KeyUsageFlags.DigitalSignature, password);
            WriteSelfSignedCertificate(encryptionPath, "CN=AriadnevFeed Test Encryption", X509KeyUsageFlags.KeyEncipherment, password);
            WriteSelfSignedCertificate(dataProtectionPath, "CN=AriadnevFeed Test Data Protection", X509KeyUsageFlags.KeyEncipherment, password);

            return new EphemeralProductionCertificates(directory, signingPath, encryptionPath, dataProtectionPath, password);
        }

        private static void WriteSelfSignedCertificate(string path, string subject, X509KeyUsageFlags usage, string password)
        {
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509KeyUsageExtension(usage, critical: true));
            var now = DateTimeOffset.UtcNow;
            using var cert = request.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(30));
            File.WriteAllBytes(path, cert.Export(X509ContentType.Pfx, password));
        }

        public void Dispose()
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }
    }
}
