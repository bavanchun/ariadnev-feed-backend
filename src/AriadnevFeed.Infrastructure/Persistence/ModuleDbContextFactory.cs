using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace AriadnevFeed.Infrastructure.Persistence;

public abstract class ModuleDbContextFactory<TContext> : IDesignTimeDbContextFactory<TContext>
    where TContext : DbContext, IModuleDbContext
{
    public TContext CreateDbContext(string[] args) =>
        Create(ModuleDbContextRegistration.CreateDesignTimeOptions<TContext>());

    protected abstract TContext Create(DbContextOptions<TContext> options);
}
