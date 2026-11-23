using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;

var builder = DistributedApplication.CreateBuilder(args);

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
    .WithHttpHealthCheck("/v1/health/ready", endpointName: "http");

builder.AddDotnetProject("api", "../AriadnevFeed.Api/AriadnevFeed.Api.csproj")
    .WithHttpEndpoint(name: "management", env: "ManagementPort", isProxied: false)
    .WithReference(ingestion).WaitFor(ingestion)
    .WithReference(database).WaitFor(database)
    .WithReference(valkey).WaitFor(valkey)
    .WithReference(broker).WaitFor(broker)
    .WaitFor(grafana)
    .WithEnvironment("OTEL_EXPORTER_OTLP_ENDPOINT", grafana.GetEndpoint("otlp"))
    .WithEnvironment("OTEL_EXPORTER_OTLP_PROTOCOL", "http/protobuf")
    .WithHttpHealthCheck("/v1/health/ready", endpointName: "management");

await builder.Build().RunAsync().ConfigureAwait(false);
