using AriadnevFeed.Infrastructure.Platform;
using AriadnevFeed.Ingestion;
using Microsoft.EntityFrameworkCore;

var migrate = args.Contains("--migrate", StringComparer.Ordinal);
var app = IngestionHost.Build(args.Where(arg => !string.Equals(arg, "--migrate", StringComparison.Ordinal)).ToArray());
await using (app.ConfigureAwait(false))
{
    if (migrate)
    {
        var scope = app.Services.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            await scope.ServiceProvider.GetRequiredService<PlatformDbContext>().Database.MigrateAsync().ConfigureAwait(false);
        }

        return;
    }

    await app.RunAsync().ConfigureAwait(false);
}
