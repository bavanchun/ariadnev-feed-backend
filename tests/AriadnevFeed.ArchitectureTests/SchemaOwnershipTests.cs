using System.Reflection;
using AriadnevFeed.Infrastructure.Persistence;
using AriadnevFeed.Infrastructure.Platform;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AriadnevFeed.ArchitectureTests;

public sealed class SchemaOwnershipTests
{
    private static readonly Assembly InfrastructureAssembly = typeof(PlatformDbContext).Assembly;

    [Fact]
    public void EveryInfrastructureDbContextImplementsModuleContractAndOrdersPlatformFirst()
    {
        var allContexts = InfrastructureAssembly.GetTypes()
            .Where(type =>
                type is { IsAbstract: false, IsInterface: false, IsGenericTypeDefinition: false } &&
                typeof(DbContext).IsAssignableFrom(type))
            .ToArray();

        Assert.NotEmpty(allContexts);
        foreach (var contextType in allContexts)
        {
            Assert.True(
                typeof(IModuleDbContext).IsAssignableFrom(contextType),
                $"Context {contextType.FullName} must implement {nameof(IModuleDbContext)}.");
        }

        var discovered = DatabaseMigrator.DiscoverContexts(InfrastructureAssembly);
        Assert.Equal(allContexts.Length, discovered.Count);
        Assert.Equal(typeof(PlatformDbContext), discovered[0]);

        var otherSchemas = discovered.Skip(1).Select(ReadSchema).ToArray();
        Assert.Equal(otherSchemas.Order(StringComparer.Ordinal).ToArray(), otherSchemas);
    }

    [Fact]
    public void EveryModuleDbContextMapsEntitiesOnlyWithinItsOwnSchema()
    {
        var discovered = DatabaseMigrator.DiscoverContexts(InfrastructureAssembly);
        Assert.NotEmpty(discovered);

        var claimedSchemas = new HashSet<string>(StringComparer.Ordinal);
        foreach (var contextType in discovered)
        {
            var expectedSchema = ReadSchema(contextType);
            Assert.False(string.IsNullOrWhiteSpace(expectedSchema));
            Assert.True(
                claimedSchemas.Add(expectedSchema),
                $"Schema '{expectedSchema}' is claimed by more than one module context.");

            using var context = CreateDesignTimeContext(contextType);
            Assert.Equal(expectedSchema, context.Model.GetDefaultSchema());

            foreach (var entity in context.Model.GetEntityTypes())
            {
                if (entity.GetTableName() is null)
                {
                    continue;
                }

                Assert.Equal(expectedSchema, entity.GetSchema());
            }
        }
    }

    [Fact]
    public void OnlyPlatformDbContextMapsOutboxOrInboxEntities()
    {
        var discovered = DatabaseMigrator.DiscoverContexts(InfrastructureAssembly);

        foreach (var contextType in discovered)
        {
            using var context = CreateDesignTimeContext(contextType);
            var mappedTables = context.Model.GetEntityTypes()
                .Where(entity => entity.GetTableName() is not null)
                .ToArray();

            if (contextType == typeof(PlatformDbContext))
            {
                Assert.Contains(mappedTables, entity => string.Equals(entity.GetTableName(), "outbox_messages", StringComparison.Ordinal));
                Assert.Contains(mappedTables, entity => string.Equals(entity.GetTableName(), "inbox_messages", StringComparison.Ordinal));
                continue;
            }

            foreach (var entity in mappedTables)
            {
                var tableName = entity.GetTableName()!;
                var clrName = entity.ClrType.Name;
                Assert.DoesNotContain("outbox", tableName, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("inbox", tableName, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("outbox", clrName, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("inbox", clrName, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    private static string ReadSchema(Type contextType) =>
        (string)typeof(SchemaOwnershipTests)
            .GetMethod(nameof(ReadSchemaCore), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(contextType)
            .Invoke(null, null)!;

    private static string ReadSchemaCore<TContext>() where TContext : IModuleDbContext => TContext.Schema;

    private static DbContext CreateDesignTimeContext(Type contextType) =>
        (DbContext)typeof(SchemaOwnershipTests)
            .GetMethod(nameof(CreateDesignTimeContextCore), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(contextType)
            .Invoke(null, null)!;

    private static TContext CreateDesignTimeContextCore<TContext>()
        where TContext : DbContext, IModuleDbContext
    {
        var options = new DbContextOptionsBuilder<TContext>()
            .UseNpgsql(config => config.MigrationsHistoryTable("__ef_migrations", TContext.Schema))
            .Options;
        return (TContext)Activator.CreateInstance(typeof(TContext), options)!;
    }
}
