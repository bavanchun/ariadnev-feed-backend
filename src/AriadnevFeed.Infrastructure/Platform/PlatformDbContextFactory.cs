using AriadnevFeed.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AriadnevFeed.Infrastructure.Platform;

internal sealed class PlatformDbContextFactory : ModuleDbContextFactory<PlatformDbContext>
{
    protected override PlatformDbContext Create(DbContextOptions<PlatformDbContext> options) =>
        new(options);
}
