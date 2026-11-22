using AriadnevFeed.Api.Hypermedia;
using AriadnevFeed.Contracts.Ingestion.V1;
using AriadnevFeed.Infrastructure.Platform;
using AriadnevFeed.ServiceDefaults;
using Microsoft.OpenApi;
using Scalar.AspNetCore;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();
builder.Services.AddPlatform();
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
app.UseExceptionHandler();
app.UseStatusCodePages();
app.MapHealthEndpoints();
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
