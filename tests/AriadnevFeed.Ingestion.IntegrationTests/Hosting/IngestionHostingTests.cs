using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using AriadnevFeed.Contracts.Ingestion.V1;
using AriadnevFeed.Ingestion.IntegrationTests.Feed;
using AriadnevFeed.ServiceDefaults;
using AriadnevFeed.Tests.Support;
using Grpc.Health.V1;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AriadnevFeed.Ingestion.IntegrationTests.Hosting;

public sealed class IngestionHostingTests(PlatformContainers platform) : IClassFixture<PlatformContainers>
{
    [Fact]
    public async Task ConfigurableGrpcListenAddressBindsNonLoopbackWhileHealthStaysOnLoopback()
    {
        var token = TestContext.Current.CancellationToken;
        var grpcPort = AllocateLoopbackPort();
        var healthPort = AllocateLoopbackPort();

        var settings = new Dictionary<string, string?>(platform.ConnectionSettings, StringComparer.Ordinal)
        {
            ["GrpcPort"] = grpcPort.ToString(CultureInfo.InvariantCulture),
            ["HealthPort"] = healthPort.ToString(CultureInfo.InvariantCulture),
            ["GrpcListenAddress"] = "0.0.0.0",
        };

        await using var host = IngestionHost.Build([], builder =>
        {
            builder.Configuration.AddInMemoryCollection(settings);
            builder.Services.DisableBackgroundPolling();
        });
        await host.StartAsync(token);

        var addresses = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses;
        Assert.NotNull(addresses);
        Assert.Contains(addresses, address =>
            address.Contains(string.Create(CultureInfo.InvariantCulture, $":{grpcPort}"), StringComparison.Ordinal) &&
            !address.Contains("127.0.0.1", StringComparison.Ordinal));
        Assert.Contains(addresses, address =>
            string.Equals(address, string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{healthPort}"), StringComparison.OrdinalIgnoreCase));

        using var grpc = GrpcChannel.ForAddress(string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{grpcPort}"));
        var grpcHealth = new Health.HealthClient(grpc);
        Assert.Equal(
            HealthCheckResponse.Types.ServingStatus.Serving,
            (await grpcHealth.CheckAsync(new HealthCheckRequest(), cancellationToken: token)).Status);
        var grpcStatus = new IngestionStatus.IngestionStatusClient(grpc);
        Assert.Equal("ready", (await grpcStatus.GetStatusAsync(new GetStatusRequest(), cancellationToken: token)).Status);

        Assert.Equal(0, await HealthProbe.RunAsync(
            ["--health-probe", $"http://localhost:{healthPort}/v1/health/ready"],
            cancellationToken: token));
        Assert.Equal(0, await HealthProbe.RunAsync(
            ["--health-probe", $"http://127.0.0.1:{healthPort}/v1/health/ready"],
            cancellationToken: token));

        // Prove the ingestion executable handles --health-probe before building the host.
        var ingestionAssemblyPath = typeof(IngestionHost).Assembly.Location;
        using var process = Process.Start(new ProcessStartInfo("dotnet")
        {
            ArgumentList = { ingestionAssemblyPath, "--health-probe", $"http://localhost:{healthPort}/v1/health/ready" },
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

        await host.StopAsync(token);
    }

    [Fact]
    public void InvalidGrpcListenAddressFailsStartup()
    {
        var settings = new Dictionary<string, string?>(platform.ConnectionSettings, StringComparer.Ordinal)
        {
            ["GrpcPort"] = "18085",
            ["HealthPort"] = "18082",
            ["GrpcListenAddress"] = "not-an-ip",
        };

        var exception = Assert.Throws<InvalidOperationException>(() =>
            IngestionHost.Build([], builder => builder.Configuration.AddInMemoryCollection(settings)));
        Assert.Contains("GrpcListenAddress", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SecretsDirectoryOverridesConnectionStringAndFailsWhenMissing()
    {
        var token = TestContext.Current.CancellationToken;
        var secretsDir = Path.Combine(Path.GetTempPath(), "ariadnev-ing-secrets-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(secretsDir);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(secretsDir, "ConnectionStrings__platform"), platform.Postgres, token);

            await using var host = IngestionHost.Build(
                [$"--SecretsDirectory={secretsDir}"],
                builder =>
                {
                    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
                    {
                        ["ConnectionStrings:platform"] = "Host=127.0.0.1;Port=1;Database=wrong;Username=wrong;Password=wrong",
                        ["ConnectionStrings:valkey"] = platform.ConnectionSettings["ConnectionStrings:valkey"],
                        ["ConnectionStrings:broker"] = platform.Broker.AbsoluteUri,
                    });
                    builder.Services.DisableBackgroundPolling();
                });

            await host.StartAsync(token);
            Assert.Equal(platform.Postgres, host.Services.GetRequiredService<IConfiguration>()["ConnectionStrings:platform"]);
            await host.StopAsync(token);

            Assert.Throws<DirectoryNotFoundException>(() =>
                IngestionHost.Build([$"--SecretsDirectory={Path.Combine(secretsDir, "missing")}"]));
        }
        finally
        {
            Directory.Delete(secretsDir, recursive: true);
        }
    }

    private static int AllocateLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
