using AriadnevFeed.Infrastructure.Persistence;
using AriadnevFeed.Ingestion;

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

        return;
    }

    await app.RunAsync().ConfigureAwait(false);
}
