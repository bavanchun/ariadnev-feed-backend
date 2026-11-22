using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace AriadnevFeed.Infrastructure.Platform;

internal sealed class PlatformDbContextFactory : IDesignTimeDbContextFactory<PlatformDbContext>
{
    public PlatformDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<PlatformDbContext>()
            .UseNpgsql(config => config.MigrationsHistoryTable("__ef_migrations", PlatformDbContext.Schema));
        return new PlatformDbContext(options.Options);
    }
}
