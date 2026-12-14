using AriadnevFeed.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AriadnevFeed.Infrastructure.Repositories;

internal sealed class RepositoriesDbContextFactory : ModuleDbContextFactory<RepositoriesDbContext>
{
    protected override RepositoriesDbContext Create(DbContextOptions<RepositoriesDbContext> options) =>
        new(options);
}
