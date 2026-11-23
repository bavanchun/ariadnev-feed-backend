using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace AriadnevFeed.Infrastructure.Persistence;

public static class ModuleDbContextRegistration
{
    internal const string MigrationsHistoryTable = "__ef_migrations";

    public static IServiceCollection AddModuleDbContext<TContext>(this IServiceCollection services)
        where TContext : DbContext, IModuleDbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddDbContext<TContext>((provider, options) =>
        {
            var connection = provider.GetRequiredService<ModuleConnection>().Connection;
            options.UseNpgsql(connection, config => config.MigrationsHistoryTable(MigrationsHistoryTable, TContext.Schema));
        });
        services.AddScoped(provider => new RegisteredModuleContext(provider.GetRequiredService<TContext>()));
        return services;
    }

    internal sealed class RegisteredModuleContext(DbContext context)
    {
        public DbContext Context { get; } = context;
    }

    internal static DbContextOptions<TContext> CreateMigrationOptions<TContext>(NpgsqlDataSource dataSource)
        where TContext : DbContext, IModuleDbContext
    {
        var builder = new DbContextOptionsBuilder<TContext>();
        builder.UseNpgsql(dataSource, config => config.MigrationsHistoryTable(MigrationsHistoryTable, TContext.Schema));
        return builder.Options;
    }

    internal static DbContextOptions<TContext> CreateDesignTimeOptions<TContext>()
        where TContext : DbContext, IModuleDbContext
    {
        var builder = new DbContextOptionsBuilder<TContext>();
        builder.UseNpgsql(config => config.MigrationsHistoryTable(MigrationsHistoryTable, TContext.Schema));
        return builder.Options;
    }
}
