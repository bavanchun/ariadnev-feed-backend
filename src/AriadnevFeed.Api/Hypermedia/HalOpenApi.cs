using System.Globalization;
using System.Text.Json.Nodes;
using AriadnevFeed.Api.Feed;
using AriadnevFeed.Api.Identity;
using AriadnevFeed.Api.Repositories;
using AriadnevFeed.Application.Feed;
using AriadnevFeed.Application.Repositories.Queries;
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

        if (type == typeof(FeedItem) &&
            schema.Properties is { } itemProperties &&
            itemProperties.TryGetValue("language", out var languageProperty) &&
            languageProperty is OpenApiSchema languageSchema)
        {
            languageSchema.Type = JsonSchemaType.String;
            languageSchema.Enum =
            [
                JsonValue.Create("vi"),
                JsonValue.Create("en"),
            ];
        }

        // The serializer reads numbers from strings too, but these resources always write them as JSON numbers.
        if (string.Equals(type.Namespace, typeof(Ranking).Namespace, StringComparison.Ordinal) &&
            schema.Properties is { } numericProperties)
        {
            foreach (var property in numericProperties.Values.OfType<OpenApiSchema>())
            {
                WriteNumbersAsNumbers(property);
                if (property.Items is OpenApiSchema items)
                {
                    WriteNumbersAsNumbers(items);
                }
            }
        }

        if (type == typeof(Ranking) &&
            schema.Properties is { } rankingProperties &&
            rankingProperties.TryGetValue("period", out var periodProperty) &&
            periodProperty is OpenApiSchema periodSchema)
        {
            periodSchema.Type = JsonSchemaType.String;
            periodSchema.Enum = [.. RankingEndpoints.PeriodKeys.Select(key => (JsonNode)JsonValue.Create(key))];
        }

        return Task.CompletedTask;
    }

    private static void WriteNumbersAsNumbers(OpenApiSchema schema)
    {
        if (schema.Type is { } schemaType &&
            (schemaType.HasFlag(JsonSchemaType.Integer) || schemaType.HasFlag(JsonSchemaType.Number)) &&
            schemaType.HasFlag(JsonSchemaType.String))
        {
            schema.Type = schemaType & ~JsonSchemaType.String;
            schema.Pattern = null;
        }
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

        // An optional link is left out of the response rather than written as null.
        foreach (var (schemaName, relation) in new[]
        {
            (nameof(FeedItemCollectionLinks), "next"),
            (nameof(RankingLinks), "next"),
            (nameof(StarHistoryLinks), "previous"),
        })
        {
            if (document.Components.Schemas is { } schemas &&
                schemas.TryGetValue(schemaName, out var linksSchema) &&
                linksSchema is OpenApiSchema linksObject &&
                linksObject.Properties is { } linksProperties &&
                linksProperties.ContainsKey(relation))
            {
                linksProperties[relation] = new OpenApiSchemaReference(nameof(Link), document);
            }
        }

        return Task.CompletedTask;
    }

    private static Task TransformOperationAsync(
        OpenApiOperation operation,
        OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken)
    {
        if (string.Equals(operation.OperationId, RootEndpoint.RouteName, StringComparison.Ordinal))
        {
            ConfigureCacheableResponses(operation);
        }
        else if (string.Equals(operation.OperationId, FeedItemEndpoints.ListRouteName, StringComparison.Ordinal))
        {
            ConfigureListFeedItemsParameters(operation);
            ConfigureCacheableResponses(operation);
        }
        else if (string.Equals(operation.OperationId, FeedItemEndpoints.GetRouteName, StringComparison.Ordinal))
        {
            ConfigureGetFeedItemParameters(operation);
            ConfigureCacheableResponses(operation);
        }
        else if (string.Equals(operation.OperationId, RankingEndpoints.RouteName, StringComparison.Ordinal))
        {
            ConfigureRankingParameters(operation);
            ConfigureCacheableResponses(operation);
        }
        else if (string.Equals(operation.OperationId, RepositoryEndpoints.RouteName, StringComparison.Ordinal) ||
                 string.Equals(operation.OperationId, RepositoryEndpoints.StarHistoryRouteName, StringComparison.Ordinal))
        {
            ConfigureRepositoryParameters(operation);
            ConfigureCacheableResponses(operation);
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

        ConfigureRateLimitResponses(operation, context.Document);

        return Task.CompletedTask;
    }

    private static void ConfigureRateLimitResponses(OpenApiOperation operation, OpenApiDocument? document)
    {
        operation.Responses ??= [];

        if (operation.Responses.TryGetValue("200", out var okResponse) && okResponse is OpenApiResponse ok)
        {
            ok.Headers ??= new Dictionary<string, IOpenApiHeader>(StringComparer.Ordinal);
            AddRateLimitHeaders(ok.Headers);
        }

        if (operation.Responses.TryGetValue("304", out var notModifiedResponse) && notModifiedResponse is OpenApiResponse notModified)
        {
            notModified.Headers ??= new Dictionary<string, IOpenApiHeader>(StringComparer.Ordinal);
            AddRateLimitHeaders(notModified.Headers);
        }

        if (!operation.Responses.TryGetValue("429", out var tooManyResponse) || tooManyResponse is not OpenApiResponse tooMany)
        {
            tooMany = new OpenApiResponse
            {
                Description = "Too Many Requests",
                Content = CreateProblemContent(document),
            };
            operation.Responses["429"] = tooMany;
        }
        else
        {
            tooMany.Description ??= "Too Many Requests";
            tooMany.Content ??= new Dictionary<string, OpenApiMediaType>(StringComparer.Ordinal);
            if (!tooMany.Content.ContainsKey(Problems.MediaType) && document is not null)
            {
                tooMany.Content[Problems.MediaType] = new OpenApiMediaType
                {
                    Schema = new OpenApiSchemaReference("ProblemDetails", document),
                };
            }
        }

        tooMany.Headers ??= new Dictionary<string, IOpenApiHeader>(StringComparer.Ordinal);
        AddRateLimitHeaders(tooMany.Headers);
        tooMany.Headers["Retry-After"] = new OpenApiHeader
        {
            Description = "Seconds to wait before making a subsequent request.",
            Schema = new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int32" },
        };
    }

    private static Dictionary<string, OpenApiMediaType>? CreateProblemContent(OpenApiDocument? document) =>
        document is null
            ? null
            : new Dictionary<string, OpenApiMediaType>(StringComparer.Ordinal)
            {
                [Problems.MediaType] = new OpenApiMediaType
                {
                    Schema = new OpenApiSchemaReference("ProblemDetails", document),
                },
            };

    private static void AddRateLimitHeaders(IDictionary<string, IOpenApiHeader> headers)
    {
        headers["RateLimit-Policy"] = new OpenApiHeader
        {
            Description = "Structured Field advertising the active rate-limit policy quota and window.",
            Schema = new OpenApiSchema { Type = JsonSchemaType.String },
        };
        headers["RateLimit"] = new OpenApiHeader
        {
            Description = "Structured Field reporting remaining quota and seconds until window reset.",
            Schema = new OpenApiSchema { Type = JsonSchemaType.String },
        };
    }

    private static void ConfigureCacheableResponses(OpenApiOperation operation)
    {
        operation.Responses ??= [];

        if (operation.Responses.TryGetValue("200", out var okResponse) && okResponse is OpenApiResponse ok)
        {
            ok.Headers ??= new Dictionary<string, IOpenApiHeader>(StringComparer.Ordinal);
            AddCacheHeaders(ok.Headers);
        }

        var notModifiedHeaders = new Dictionary<string, IOpenApiHeader>(StringComparer.Ordinal);
        AddCacheHeaders(notModifiedHeaders);
        operation.Responses["304"] = new OpenApiResponse
        {
            Description = "Not Modified",
            Headers = notModifiedHeaders,
        };
    }

    private static void AddCacheHeaders(IDictionary<string, IOpenApiHeader> headers)
    {
        headers["ETag"] = new OpenApiHeader
        {
            Description = "Strong entity tag computed from the negotiated media type and serialized representation.",
            Schema = new OpenApiSchema { Type = JsonSchemaType.String },
        };
        headers["Cache-Control"] = new OpenApiHeader
        {
            Description = "Cache directives for the representation.",
            Schema = new OpenApiSchema { Type = JsonSchemaType.String },
        };
        headers["Vary"] = new OpenApiHeader
        {
            Description = "Request headers that affect content negotiation.",
            Schema = new OpenApiSchema { Type = JsonSchemaType.String },
        };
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

    private static void ConfigureRankingParameters(OpenApiOperation operation)
    {
        if (operation.Parameters is null)
        {
            return;
        }

        foreach (var parameter in operation.Parameters.OfType<OpenApiParameter>())
        {
            if (string.Equals(parameter.Name, "period", StringComparison.Ordinal))
            {
                parameter.Description = "Length of the rolling window: one, seven or thirty UTC days.";
                parameter.Schema = new OpenApiSchema
                {
                    Type = JsonSchemaType.String,
                    Enum = [.. RankingEndpoints.PeriodKeys.Select(key => (JsonNode)JsonValue.Create(key))],
                };
            }
            else if (string.Equals(parameter.Name, "cursor", StringComparison.Ordinal))
            {
                parameter.Description = "Opaque pagination cursor returned by a previous page's next link.";
                parameter.Schema = new OpenApiSchema { Type = JsonSchemaType.String, MaxLength = RepositoryCursors.MaxLength };
            }
            else if (string.Equals(parameter.Name, "limit", StringComparison.Ordinal))
            {
                parameter.Description = "Maximum number of places to return (1 to 100, default 50).";
                parameter.Schema = new OpenApiSchema
                {
                    Type = JsonSchemaType.Integer,
                    Format = "int32",
                    Minimum = GetRanking.MinLimit.ToString(CultureInfo.InvariantCulture),
                    Maximum = GetRanking.MaxLimit.ToString(CultureInfo.InvariantCulture),
                    Default = JsonValue.Create(GetRanking.DefaultLimit),
                };
            }
        }
    }

    private static void ConfigureRepositoryParameters(OpenApiOperation operation)
    {
        if (operation.Parameters is null)
        {
            return;
        }

        foreach (var parameter in operation.Parameters.OfType<OpenApiParameter>())
        {
            if (string.Equals(parameter.Name, "owner", StringComparison.Ordinal))
            {
                parameter.Description = "GitHub account that owns the repository, compared without regard to case.";
                parameter.Schema = new OpenApiSchema
                {
                    Type = JsonSchemaType.String,
                    Pattern = "^[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})$",
                };
            }
            else if (string.Equals(parameter.Name, "name", StringComparison.Ordinal))
            {
                parameter.Description = "Repository name, compared without regard to case. A former name is followed.";
                parameter.Schema = new OpenApiSchema
                {
                    Type = JsonSchemaType.String,
                    Pattern = "^[A-Za-z0-9._-]{1,100}$",
                };
            }
            else if (string.Equals(parameter.Name, "cursor", StringComparison.Ordinal))
            {
                parameter.Description = "Opaque cursor returned by a later window's previous link.";
                parameter.Schema = new OpenApiSchema { Type = JsonSchemaType.String, MaxLength = RepositoryCursors.MaxLength };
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
