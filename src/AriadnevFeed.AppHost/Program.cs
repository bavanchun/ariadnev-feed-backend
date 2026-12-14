using AriadnevFeed.AppHost;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;

var builder = DistributedApplication.CreateBuilder(args);
var standInOptions = StandInOptions.Resolve(
    args,
    builder.Environment.EnvironmentName,
    Environment.GetEnvironmentVariable);

SecretParameterAliases.Apply(builder.Configuration, Environment.GetEnvironmentVariable);

const string postgresImage = "pgvector/pgvector";
const string postgresTag = "0.8.7-pg18";
var postgres = builder.AddPostgres("postgres").WithImage(postgresImage, postgresTag);
var database = postgres.AddDatabase("platform");
var valkey = builder.AddValkey("valkey").WithImageTag("9.2.0");
var broker = builder.AddRabbitMQ("broker").WithImageTag("4.3.7-management");
var grafana = builder.AddContainer("otel-lgtm", "grafana/otel-lgtm", "0.41.1")
    .WithHttpEndpoint(targetPort: 3000, name: "grafana")
    .WithHttpEndpoint(targetPort: 4318, name: "otlp")
    .WithHttpHealthCheck("/api/health", endpointName: "grafana");

var backupDirectory = Path.GetFullPath("../../.local/backups", builder.AppHostDirectory);
Directory.CreateDirectory(backupDirectory);
var backup = builder.AddContainer("platform-backup", postgresImage, postgresTag)
    .WithReference(database)
    .WithEnvironment("PGHOST", postgres.Resource.PrimaryEndpoint.Property(EndpointProperty.Host))
    .WithEnvironment("PGPORT", postgres.Resource.PrimaryEndpoint.Property(EndpointProperty.Port))
    .WithEnvironment("PGUSER", "postgres")
    .WithEnvironment("PGPASSWORD", postgres.Resource.PasswordParameter)
    .WithEnvironment("PGDATABASE", "platform")
    .WithBindMount(backupDirectory, "/backups")
    .WithEntrypoint("/bin/sh")
    .WithArgs("-ec", """
        umask 077
        backup=$(mktemp /backups/platform.XXXXXXXX)
        trap 'rm -f "$backup"' EXIT
        pg_dump --format=custom --file="$backup"
        pg_restore --list "$backup" >/dev/null
        mv "$backup" "$backup.dump"
        """)
    .WaitFor(database);

const string ingestionProject = "../AriadnevFeed.Ingestion/AriadnevFeed.Ingestion.csproj";
var migration = builder.AddDotnetProject("platform-migration", ingestionProject, options => options.ExcludeLaunchProfile = true)
    .WithArgs("--migrate")
    .WithReference(database)
    .WaitForCompletion(backup);

var ingestion = builder.AddDotnetProject("ingestion", ingestionProject)
    .WithHttpEndpoint(port: 18085, name: "grpc", env: "GrpcPort")
    .WithHttpEndpoint(name: "http", env: "HealthPort")
    .WithReference(database).WaitForCompletion(migration)
    .WithReference(valkey).WaitFor(valkey)
    .WithReference(broker).WaitFor(broker)
    .WaitFor(grafana)
    .WithEnvironment("OTEL_EXPORTER_OTLP_ENDPOINT", grafana.GetEndpoint("otlp"))
    .WithEnvironment("OTEL_EXPORTER_OTLP_PROTOCOL", "http/protobuf")
    .WithEnvironment("Repositories__Collection__Enabled", "true")
    .WithHttpHealthCheck("/v1/health/ready", endpointName: "http");

var webClientSecret = builder.AddParameter("web-client-secret", secret: true);

var api = builder.AddDotnetProject("api", "../AriadnevFeed.Api/AriadnevFeed.Api.csproj")
    .WithHttpEndpoint(name: "management", env: "ManagementPort", isProxied: false)
    .WithReference(ingestion).WaitFor(ingestion)
    .WithReference(database).WaitFor(database)
    .WithReference(valkey).WaitFor(valkey)
    .WithReference(broker).WaitFor(broker)
    .WaitFor(grafana)
    .WithEnvironment("OTEL_EXPORTER_OTLP_ENDPOINT", grafana.GetEndpoint("otlp"))
    .WithEnvironment("OTEL_EXPORTER_OTLP_PROTOCOL", "http/protobuf")
    .WithEnvironment("Identity__Clients__Web__ClientSecret", webClientSecret)
    .WithHttpHealthCheck("/v1/health/ready", endpointName: "management");

api.WithEnvironment("Identity__Issuer", ReferenceExpression.Create($"{api.GetEndpoint("http")}/v1/"));

if (standInOptions.UseGitHubStandIn)
{
    var standInClientId = "ariadnev-dev-github-stand-in";
    var standInClientSecret = Guid.NewGuid().ToString("N");
    var standInApiToken = Guid.NewGuid().ToString("N");
    var standIn = builder.AddDotnetProject(
            "github-stand-in",
            "../../tests/Support/GitHubStandIn/GitHubStandIn.csproj",
            options => options.ExcludeLaunchProfile = true)
        .WithHttpEndpoint(name: "http", env: "ASPNETCORE_HTTP_PORTS")
        .WithEnvironment("GitHubStandIn__ClientId", standInClientId)
        .WithEnvironment("GitHubStandIn__ClientSecret", standInClientSecret)
        .WithEnvironment("GitHubStandIn__ApiToken", standInApiToken)
        .WithHttpHealthCheck("/health", endpointName: "http");

    var standInEndpoint = standIn.GetEndpoint("http");
    api.WaitFor(standIn)
        .WithEnvironment("Identity__GitHub__ClientId", standInClientId)
        .WithEnvironment("Identity__GitHub__ClientSecret", standInClientSecret)
        .WithEnvironment("Identity__GitHub__AuthorizationEndpoint", ReferenceExpression.Create($"{standInEndpoint}/login/oauth/authorize"))
        .WithEnvironment("Identity__GitHub__TokenEndpoint", ReferenceExpression.Create($"{standInEndpoint}/login/oauth/access_token"))
        .WithEnvironment("Identity__GitHub__UserInformationEndpoint", ReferenceExpression.Create($"{standInEndpoint}/user"));

    ingestion.WaitFor(standIn)
        .WithEnvironment("Repositories__GitHub__ApiBaseUrl", ReferenceExpression.Create($"{standInEndpoint}/"))
        .WithEnvironment("Repositories__GitHub__Token", standInApiToken)
        .WithEnvironment("Repositories__GitHub__AllowPrivateAddresses", "true");

    if (standInOptions.DevelopmentAdmin)
    {
        // The stand-in asks which development account signs in, and the API gives its admin
        // account the admin role at sign-in (Debug builds in Development only).
        standIn.WithEnvironment("GitHubStandIn__OfferAdmin", "true");
        api.WithEnvironment(
            "Identity__DevelopmentAdminGitHubIds__0",
            StandInOptions.DevelopmentAdminGitHubId.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    if (standInOptions.SeedRepositories)
    {
        ingestion.WithEnvironment("Repositories__SeedDevelopmentData", "true");
    }

    if (standInOptions.SeedFeed)
    {
        ingestion.WithEnvironment("Ingestion__AllowPrivateAddresses", "true")
            .WithEnvironment("Ingestion__Sources__1__Key", "stand-in-development-feed")
            .WithEnvironment("Ingestion__Sources__1__Name", "Stand-in Development Feed")
            .WithEnvironment("Ingestion__Sources__1__FeedUrl", ReferenceExpression.Create($"{standInEndpoint}/feeds/development.xml"))
            .WithEnvironment("Ingestion__Sources__1__SiteUrl", "https://standin.example.com/")
            .WithEnvironment("Ingestion__Sources__1__Language", "en")
            .WithEnvironment("Ingestion__Sources__1__PollIntervalMinutes", "15")
            .WithEnvironment("Ingestion__Sources__1__ApprovedOn", "2026-11-26")
            .WithEnvironment("Ingestion__Sources__1__Licence", "CC0-1.0")
            .WithEnvironment("Ingestion__Sources__1__TermsUrl", "https://standin.example.com/terms")
            .WithEnvironment("Ingestion__Sources__1__ExcerptPermitted", "true")
            .WithEnvironment("Ingestion__Sources__1__ExcerptMaxLength", "500");
    }
}
else
{
    var gitHubClientId = builder.AddParameter("github-client-id", secret: true);
    var gitHubClientSecret = builder.AddParameter("github-client-secret", secret: true);
    api.WithEnvironment("Identity__GitHub__ClientId", gitHubClientId)
        .WithEnvironment("Identity__GitHub__ClientSecret", gitHubClientSecret);
    var gitHubApiToken = builder.AddParameter("github-api-token", secret: true);
    ingestion.WithEnvironment("Repositories__GitHub__Token", gitHubApiToken);
}

await builder.Build().RunAsync().ConfigureAwait(false);
