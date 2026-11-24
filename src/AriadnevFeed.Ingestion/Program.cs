using AriadnevFeed.Infrastructure.Persistence;
using AriadnevFeed.Ingestion;
using AriadnevFeed.ServiceDefaults;

if (args.Length > 0 && string.Equals(args[0], "--health-probe", StringComparison.Ordinal))
{
    return await HealthProbe.RunAsync(args).ConfigureAwait(false);
}

var migrate = args.Contains("--migrate", StringComparer.Ordinal);
var app = IngestionHost.Build(args.Where(arg => !string.Equals(arg, "--migrate", StringComparison.Ordinal)).ToArray());
await using (app.ConfigureAwait(false))
{
    if (migrate)
    {
        var scope = app.Services.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            await scope.ServiceProvider.GetRequiredService<DatabaseMigrator>().MigrateAsync().ConfigureAwait(false);
        }

        return 0;
    }

    await app.RunAsync().ConfigureAwait(false);
}

return 0;
