using AriadnevFeed.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AriadnevFeed.Infrastructure.Ingestion;

internal sealed class IngestionDbContextFactory : ModuleDbContextFactory<IngestionDbContext>
{
    protected override IngestionDbContext Create(DbContextOptions<IngestionDbContext> options) =>
        new(options);
}
