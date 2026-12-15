using AriadnevFeed.Api.Feed;
using AriadnevFeed.Api.Hosting;
using AriadnevFeed.Api.Hypermedia;
using AriadnevFeed.Api.Identity;
using AriadnevFeed.Api.Repositories;
using AriadnevFeed.Api.Repositories.Live;
using AriadnevFeed.Contracts.Ingestion.V1;
using AriadnevFeed.Infrastructure.Feed;
using AriadnevFeed.Infrastructure.Platform;
using AriadnevFeed.Infrastructure.Repositories;
using AriadnevFeed.ServiceDefaults;
using Scalar.AspNetCore;

if (args.Length > 0 && string.Equals(args[0], "--health-probe", StringComparison.Ordinal))
{
    return await HealthProbe.RunAsync(args).ConfigureAwait(false);
}

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();
builder.Services.AddPlatform();
builder.Services.AddFeedModule();
builder.Services.AddRepositoriesModule();
builder.Services.AddRankingEvents(builder.Configuration);
builder.Services.AddApiIdentity(builder.Configuration, builder.Environment);
builder.Services.AddProblemDetails();
builder.Services.AddApiRateLimiting(builder.Configuration);
builder.Services.AddOpenApi("v1", options => options.AddHalSchemas());
builder.Services.AddGrpcClient<IngestionStatus.IngestionStatusClient>(options =>
    options.Address = new Uri("http://_grpc.ingestion"));

var app = builder.Build();
var managementPort = app.Configuration.GetValue<int?>("ManagementPort");
if (managementPort is > 0 and <= 65535)
{
    var port = managementPort.Value;
    var managementHost = app.Configuration["ManagementHost"];
    var host = string.IsNullOrWhiteSpace(managementHost) ? "127.0.0.1" : managementHost;
    var managementUrl = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"http://{host}:{port}");
    if (app.Urls.Count == 0)
    {
        var configuredUrls = app.Configuration[WebHostDefaults.ServerUrlsKey];
        if (!string.IsNullOrWhiteSpace(configuredUrls))
        {
            foreach (var url in configuredUrls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                app.Urls.Add(url);
            }
        }
        else
        {
            if (app.Configuration["http_ports"] is { } httpPorts && !string.IsNullOrWhiteSpace(httpPorts))
            {
                foreach (var httpPort in httpPorts.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    app.Urls.Add($"http://*:{httpPort}");
                }
            }

            if (app.Configuration["https_ports"] is { } httpsPorts && !string.IsNullOrWhiteSpace(httpsPorts))
            {
                foreach (var httpsPort in httpsPorts.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    app.Urls.Add($"https://*:{httpsPort}");
                }
            }
        }
    }

    if (app.Urls.Count == 0)
    {
        throw new InvalidOperationException(
            "ManagementPort requires at least one public listener configured via urls/ASPNETCORE_URLS, http_ports, or https_ports.");
    }

    if (!app.Urls.Contains(managementUrl, StringComparer.OrdinalIgnoreCase))
    {
        app.Urls.Add(managementUrl);
    }
}

app.UseConfiguredForwardedHeaders();
app.UseExceptionHandler();
app.UseChallengeCacheHeaders();
app.UseStatusCodePages();
app.UseApiRateLimiting();
app.UseAuthentication();
app.UseAuthorization();
app.MapHealthEndpoints();
app.MapIdentityEndpoints();
if (managementPort is > 0 and <= 65535)
{
    app.MapReadinessEndpoint(managementPort.Value, requireHost: true);
}
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi("/v1/openapi/{documentName}.json");
    app.MapScalarApiReference("/v1/reference", options => options.WithOpenApiRoutePattern("/v1/openapi/{documentName}.json"));
}

var versions = app.MapGroup("/v1")
    .WithMetadata(new ProducesResponseTypeMetadata(
        StatusCodes.Status429TooManyRequests,
        typeof(Microsoft.AspNetCore.Mvc.ProblemDetails),
        [Problems.MediaType]));
versions.MapGet(string.Empty, RootEndpoint.Get)
    .WithName(RootEndpoint.RouteName)
    .WithSummary("Root resource")
    .WithDescription("Entry point of the API. Follow the links in the response to discover the rest.")
    .Produces<RootResource>(StatusCodes.Status200OK, RootEndpoint.HalForms, RootEndpoint.Hal)
    .ProducesProblem(StatusCodes.Status400BadRequest)
    .ProducesProblem(StatusCodes.Status406NotAcceptable)
    .ProducesProblem(StatusCodes.Status500InternalServerError);
versions.MapFeedEndpoints();
versions.MapRankingEndpoints();
versions.MapRankingEventEndpoints();
versions.MapRepositoryEndpoints();
versions.MapCurrentUserEndpoint();

await app.RunAsync().ConfigureAwait(false);
return 0;
