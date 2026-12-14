using System.Net;
using AriadnevFeed.Infrastructure.Feed;
using AriadnevFeed.Infrastructure.Ingestion;
using AriadnevFeed.Infrastructure.Platform;
using AriadnevFeed.Infrastructure.Repositories;
using AriadnevFeed.ServiceDefaults;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace AriadnevFeed.Ingestion;

public static class IngestionHost
{
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ApplicationName = typeof(IngestionHost).Assembly.GetName().Name,
        });
        builder.AddServiceDefaults();
        builder.Services.AddPlatform();
        builder.Services.AddPlatformMessaging();
        builder.Services.AddIngestionModule(builder.Configuration);
        builder.Services.AddFeedModule();
        builder.Services.AddRepositoriesModule();
        builder.Services.AddRepositoriesGitHubClient(builder.Configuration);
        builder.Services.AddRepositoriesCollection();
        builder.Services.AddFeedConsumer();
        builder.Services.AddHostedService<SourcePollingService>();
#if DEBUG
        // Registered before the collection service, so the history exists before its first run.
        DevelopmentRepositorySeeder.Register(builder.Services, builder.Environment, builder.Configuration);
#endif
        builder.Services.AddHostedService<RepositoryCollectionService>();
        builder.Services.AddGrpc();
        builder.Services.AddGrpcHealthChecks();

        builder.WebHost.ConfigureKestrel(options =>
        {
            var grpcListenAddress = ResolveGrpcListenAddress(builder.Configuration);
            var grpcPort = builder.Configuration.GetValue<int?>("GrpcPort");
            if (grpcPort is { } port)
            {
                options.Listen(grpcListenAddress, port, endpoint => endpoint.Protocols = HttpProtocols.Http2);
                var httpPort = builder.Configuration.GetValue<int?>("HealthPort");
                if (httpPort is { } healthPort)
                {
                    options.Listen(IPAddress.Loopback, healthPort, endpoint => endpoint.Protocols = HttpProtocols.Http1);
                }
            }
            else
            {
                options.ConfigureEndpointDefaults(endpoint => endpoint.Protocols = HttpProtocols.Http2);
            }
        });
        configure?.Invoke(builder);
        builder.AddSecretsDirectory();
        _ = ResolveGrpcListenAddress(builder.Configuration);
        var app = builder.Build();
        app.MapHealthEndpoints();
        if (app.Configuration.GetValue<int?>("HealthPort") is { } healthPort)
        {
            app.MapReadinessEndpoint(healthPort, requireHost: false);
        }

        app.MapGrpcHealthChecksService();
        app.MapGrpcService<StatusService>();
#if DEBUG
        DevelopmentRepositorySeeder.MapNextDay(app);
#endif
        return app;
    }

    internal static IPAddress ResolveGrpcListenAddress(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var rawAddress = configuration["GrpcListenAddress"];
        if (string.IsNullOrWhiteSpace(rawAddress))
        {
            return IPAddress.Loopback;
        }

        if (!IPAddress.TryParse(rawAddress.Trim(), out var parsed))
        {
            throw new InvalidOperationException(
                $"Invalid IP address '{rawAddress}' in configuration key 'GrpcListenAddress'.");
        }

        return parsed;
    }
}
