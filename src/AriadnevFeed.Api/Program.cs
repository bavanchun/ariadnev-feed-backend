using AriadnevFeed.Api.Hypermedia;
using AriadnevFeed.Api.Identity;
using AriadnevFeed.Contracts.Ingestion.V1;
using AriadnevFeed.Infrastructure.Platform;
using AriadnevFeed.ServiceDefaults;
using Microsoft.OpenApi;
using Scalar.AspNetCore;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();
builder.Services.AddPlatform();
builder.Services.AddApiIdentity(builder.Configuration, builder.Environment);
builder.Services.AddProblemDetails();
builder.Services.AddOpenApi("v1", options =>
{
    options.AddSchemaTransformer((schema, context, _) =>
    {
        if (context.JsonTypeInfo.Type == typeof(Link) && schema.Properties is { } properties)
        {
            foreach (var property in properties.Values.OfType<OpenApiSchema>())
            {
                property.Type &= ~JsonSchemaType.Null;
            }
        }

        return Task.CompletedTask;
    });
    options.AddDocumentTransformer((document, _, _) =>
    {
        document.Info.Title = "AriadnevFeed API";
        document.Info.Version = "1.0.0";
        document.Info.Description = "Hypermedia API for AriadnevFeed.";
        document.Info.Contact = new OpenApiContact { Name = "AriadnevFeed maintainers" };
        document.Servers = [new OpenApiServer { Url = "/" }];
        return Task.CompletedTask;
    });
});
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

app.UseExceptionHandler();
app.UseStatusCodePages();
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

var versions = app.MapGroup("/v1");
versions.MapGet(string.Empty, RootEndpoint.Get)
    .WithName("getRoot")
    .WithSummary("Root resource")
    .WithDescription("Entry point of the API. Follow the links in the response to discover the rest.")
    .Produces<Resource>(StatusCodes.Status200OK, RootEndpoint.HalForms, RootEndpoint.Hal)
    .ProducesProblem(StatusCodes.Status400BadRequest)
    .ProducesProblem(StatusCodes.Status406NotAcceptable)
    .ProducesProblem(StatusCodes.Status500InternalServerError);

await app.RunAsync().ConfigureAwait(false);
