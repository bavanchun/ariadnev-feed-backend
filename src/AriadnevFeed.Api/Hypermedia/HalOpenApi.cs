using System.Globalization;
using System.Text.Json.Nodes;
using AriadnevFeed.Api.Feed;
using AriadnevFeed.Api.Identity;
using AriadnevFeed.Application.Feed;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace AriadnevFeed.Api.Hypermedia;

internal static class HalOpenApi
{
    internal const string OidcSecuritySchemeName = "oidc";
    internal const string OpenIdConfigurationPath = "/v1/.well-known/openid-configuration";

    public static OpenApiOptions AddHalSchemas(this OpenApiOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var defaultCreateSchemaReferenceId = options.CreateSchemaReferenceId;
        options.CreateSchemaReferenceId = type =>
            type.Type == typeof(FeedItemCollectionResource)
                ? "FeedItemCollection"
                : defaultCreateSchemaReferenceId(type);

        options.AddSchemaTransformer(TransformHalSchemasAsync);
        options.AddDocumentTransformer(TransformDocumentAsync);
        options.AddOperationTransformer(TransformOperationAsync);

        return options;
    }

    private static Task TransformHalSchemasAsync(
        OpenApiSchema schema,
        OpenApiSchemaTransformerContext context,
        CancellationToken cancellationToken)
    {
        var type = context.JsonTypeInfo.Type;
        if (type == typeof(Link) && schema.Properties is { } linkProperties)
        {
            foreach (var property in linkProperties.Values.OfType<OpenApiSchema>())
            {
                property.Type &= ~JsonSchemaType.Null;
            }
        }

        if (type == typeof(FeedItemCollectionResource) &&
            schema.Properties is { } collectionProperties &&
            collectionProperties.TryGetValue("pageSize", out var pageSizeProperty) &&
            pageSizeProperty is OpenApiSchema pageSizeSchema)
        {
            pageSizeSchema.Type = JsonSchemaType.Integer;
            pageSizeSchema.Format = "int32";
            pageSizeSchema.Pattern = null;
            pageSizeSchema.Minimum = ListFeedItems.MinLimit.ToString(CultureInfo.InvariantCulture);
            pageSizeSchema.Maximum = ListFeedItems.MaxLimit.ToString(CultureInfo.InvariantCulture);
        }

        return Task.CompletedTask;
    }

    private static Task TransformDocumentAsync(
        OpenApiDocument document,
        OpenApiDocumentTransformerContext context,
        CancellationToken cancellationToken)
    {
        document.Info.Title = "AriadnevFeed API";
        document.Info.Version = "1.0.0";
        document.Info.Description = "Hypermedia API for AriadnevFeed.";
        document.Info.Contact = new OpenApiContact { Name = "AriadnevFeed maintainers" };
        document.Servers = [new OpenApiServer { Url = "/" }];

        document.Components ??= new OpenApiComponents();
        document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>(StringComparer.Ordinal);
        document.Components.SecuritySchemes[OidcSecuritySchemeName] = new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.OpenIdConnect,
            OpenIdConnectUrl = new Uri(OpenIdConfigurationPath, UriKind.Relative),
            Description = "OpenID Connect bearer token issued by the AriadnevFeed identity provider.",
        };

        if (document.Components.Schemas is { } schemas &&
            schemas.TryGetValue(nameof(FeedItemCollectionLinks), out var collectionLinksSchema) &&
            collectionLinksSchema is OpenApiSchema linksObject &&
            linksObject.Properties is { } linksProperties &&
            linksProperties.ContainsKey("next"))
        {
            linksProperties["next"] = new OpenApiSchemaReference(nameof(Link), document);
        }

        return Task.CompletedTask;
    }

    private static Task TransformOperationAsync(
        OpenApiOperation operation,
        OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken)
    {
        if (string.Equals(operation.OperationId, FeedItemEndpoints.ListRouteName, StringComparison.Ordinal))
        {
            ConfigureListFeedItemsParameters(operation);
        }
        else if (string.Equals(operation.OperationId, FeedItemEndpoints.GetRouteName, StringComparison.Ordinal))
        {
            ConfigureGetFeedItemParameters(operation);
        }
        else if (string.Equals(operation.OperationId, CurrentUserEndpoint.RouteName, StringComparison.Ordinal))
        {
            operation.Security ??= [];
            operation.Security.Add(new OpenApiSecurityRequirement
            {
                [new OpenApiSecuritySchemeReference(OidcSecuritySchemeName, context.Document)] =
                [
                    IdentityOptions.DefaultApiScope,
                ],
            });
        }

        return Task.CompletedTask;
    }

    private static void ConfigureListFeedItemsParameters(OpenApiOperation operation)
    {
        if (operation.Parameters is null)
        {
            return;
        }

        foreach (var parameter in operation.Parameters.OfType<OpenApiParameter>())
        {
            if (string.Equals(parameter.Name, "cursor", StringComparison.Ordinal))
            {
                parameter.Description = "Opaque pagination cursor returned by a previous page's next link.";
                parameter.Schema = new OpenApiSchema
                {
                    Type = JsonSchemaType.String,
                    MaxLength = FeedItemEndpoints.MaxCursorLength,
                };
            }
            else if (string.Equals(parameter.Name, "limit", StringComparison.Ordinal))
            {
                parameter.Description = "Maximum number of feed items to return (1 to 50, default 20).";
                parameter.Schema = new OpenApiSchema
                {
                    Type = JsonSchemaType.Integer,
                    Format = "int32",
                    Minimum = ListFeedItems.MinLimit.ToString(CultureInfo.InvariantCulture),
                    Maximum = ListFeedItems.MaxLimit.ToString(CultureInfo.InvariantCulture),
                    Default = JsonValue.Create(ListFeedItems.DefaultLimit),
                };
            }
        }
    }

    private static void ConfigureGetFeedItemParameters(OpenApiOperation operation)
    {
        if (operation.Parameters is null)
        {
            return;
        }

        foreach (var parameter in operation.Parameters.OfType<OpenApiParameter>())
        {
            if (string.Equals(parameter.Name, "id", StringComparison.Ordinal))
            {
                parameter.Description = "Unique identifier of the feed item (UUID v7).";
            }
        }
    }
}
