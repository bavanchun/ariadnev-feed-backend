using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AriadnevFeed.Infrastructure.Persistence;

public sealed class DatabaseMigrator(NpgsqlDataSource dataSource)
{
    private const string PlatformSchema = "platform";

    private static readonly MethodInfo ReadSchemaMethod = typeof(DatabaseMigrator)
        .GetMethod(nameof(ReadSchemaCore), BindingFlags.Static | BindingFlags.NonPublic)!;

    private static readonly MethodInfo MigrateContextMethod = typeof(DatabaseMigrator)
        .GetMethod(nameof(MigrateContextAsync), BindingFlags.Instance | BindingFlags.NonPublic)!;

    public static IReadOnlyList<Type> DiscoverContexts(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        return assembly.GetTypes()
            .Where(type =>
                type is { IsAbstract: false, IsInterface: false, IsGenericTypeDefinition: false } &&
                typeof(DbContext).IsAssignableFrom(type) &&
                typeof(IModuleDbContext).IsAssignableFrom(type))
            .Select(type => (Type: type, Schema: ReadSchema(type)))
            .OrderBy(entry => string.Equals(entry.Schema, PlatformSchema, StringComparison.Ordinal) ? 0 : 1)
            .ThenBy(entry => entry.Schema, StringComparer.Ordinal)
            .ThenBy(entry => entry.Type.FullName, StringComparer.Ordinal)
            .Select(entry => entry.Type)
            .ToArray();
    }

    public Task MigrateAsync(CancellationToken cancellationToken = default) =>
        MigrateAsync(typeof(DatabaseMigrator).Assembly, cancellationToken);

    public async Task MigrateAsync(Assembly assembly, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        var contexts = DiscoverContexts(assembly);
        foreach (var contextType in contexts)
        {
            var migrateTask = (Task)MigrateContextMethod
                .MakeGenericMethod(contextType)
                .Invoke(this, [cancellationToken])!;
            await migrateTask.ConfigureAwait(false);
        }
    }

    private async Task MigrateContextAsync<TContext>(CancellationToken cancellationToken)
        where TContext : DbContext, IModuleDbContext
    {
        var options = ModuleDbContextRegistration.CreateMigrationOptions<TContext>(dataSource);
        var context = (TContext)(Activator.CreateInstance(
            typeof(TContext),
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            args: [options],
            culture: null)
            ?? throw new InvalidOperationException($"Failed to create module DbContext {typeof(TContext).FullName}."));
        await using (context.ConfigureAwait(false))
        {
            await context.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static string ReadSchema(Type contextType)
    {
        var schema = (string)ReadSchemaMethod.MakeGenericMethod(contextType).Invoke(null, null)!;
        if (string.IsNullOrWhiteSpace(schema))
        {
            throw new InvalidOperationException($"Module DbContext {contextType.FullName} returned an empty schema name.");
        }

        return schema;
    }

    private static string ReadSchemaCore<TContext>() where TContext : IModuleDbContext => TContext.Schema;
}
