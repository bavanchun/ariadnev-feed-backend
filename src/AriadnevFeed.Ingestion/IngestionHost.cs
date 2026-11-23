using AriadnevFeed.Infrastructure.Feed;
using AriadnevFeed.Infrastructure.Ingestion;
using AriadnevFeed.Infrastructure.Platform;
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
        builder.Services.AddFeedConsumer();
        builder.Services.AddHostedService<SourcePollingService>();
        builder.Services.AddGrpc();
        builder.Services.AddGrpcHealthChecks();

        builder.WebHost.ConfigureKestrel(options =>
        {
            var grpcPort = builder.Configuration.GetValue<int?>("GrpcPort");
            if (grpcPort is { } port)
            {
                options.Listen(System.Net.IPAddress.Loopback, port, endpoint => endpoint.Protocols = HttpProtocols.Http2);
                var httpPort = builder.Configuration.GetValue<int?>("HealthPort");
                if (httpPort is { } healthPort)
                {
                    options.Listen(System.Net.IPAddress.Loopback, healthPort, endpoint => endpoint.Protocols = HttpProtocols.Http1);
                }
            }
            else
            {
                options.ConfigureEndpointDefaults(endpoint => endpoint.Protocols = HttpProtocols.Http2);
            }
        });
        configure?.Invoke(builder);
        var app = builder.Build();
        app.MapHealthEndpoints();
        if (app.Configuration.GetValue<int?>("HealthPort") is { } healthPort)
        {
            app.MapReadinessEndpoint(healthPort, requireHost: false);
        }

        app.MapGrpcHealthChecksService();
        app.MapGrpcService<StatusService>();
        return app;
    }
}
