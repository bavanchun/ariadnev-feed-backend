using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace AriadnevFeed.ServiceDefaults;

public static class ServiceDefaultsExtensions
{
    private static readonly string[] ReadinessMethods = [HttpMethods.Get, HttpMethods.Head];

    public static void AddServiceDefaults(this IHostApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.AddSecretsDirectory();
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.TryAddSingleton<ReadinessReportCache>();
        builder.Services.AddHealthChecks();
        builder.Services.AddServiceDiscovery();
        builder.Services.ConfigureHttpClientDefaults(client => client.AddServiceDiscovery());
        builder.Logging.AddOpenTelemetry(options => options.IncludeScopes = true);
        var telemetry = builder.Services.AddOpenTelemetry()
            .WithTracing(tracing => tracing
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddNpgsql()
                .AddSource("AriadnevFeed.*"))
            .WithMetrics(metrics => metrics
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation()
                .AddMeter("AriadnevFeed.*"));
        if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            telemetry.UseOtlpExporter();
        }
    }

    public static void MapHealthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var liveness = new HealthCheckOptions { Predicate = HealthEndpoints.IsLiveCheck };
        endpoints.MapHealthChecks(HealthEndpoints.LivenessPath, liveness).WithMetadata(new ExcludeFromDescriptionAttribute());
        endpoints.MapHealthChecks(HealthEndpoints.AlivePath, liveness).WithMetadata(new ExcludeFromDescriptionAttribute());
    }

    public static void MapReadinessEndpoint(this IEndpointRouteBuilder endpoints, int managementPort, bool requireHost = true)
    {
        var readiness = endpoints.MapMethods(
            HealthEndpoints.ReadinessPath,
            ReadinessMethods,
            async (HttpContext context, ReadinessReportCache cache, CancellationToken cancellationToken) =>
            {
                if (context.Connection.LocalPort != 0 && context.Connection.LocalPort != managementPort)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }

                var report = await cache.GetReportAsync(cancellationToken).ConfigureAwait(false);
                await HealthEndpoints.WriteReadinessResponseAsync(context, report).ConfigureAwait(false);
            })
            .WithMetadata(new ExcludeFromDescriptionAttribute());

        if (requireHost)
        {
            readiness.RequireHost(string.Create(CultureInfo.InvariantCulture, $"*:{managementPort}"));
        }
    }
}
