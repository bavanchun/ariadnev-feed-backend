using System.Reflection;
using ArchUnitNET.Fluent;
using ArchUnitNET.Loader;
using ArchUnitNET.xUnitV3;
using AriadnevFeed.Application;
using AriadnevFeed.Application.Feed;
using AriadnevFeed.Application.Ingestion.Events;
using AriadnevFeed.Domain.Feed;
using AriadnevFeed.Infrastructure.Feed;
using AriadnevFeed.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AriadnevFeed.ArchitectureTests;

public sealed class FeedModuleTests
{
    private static readonly Assembly[] Layers =
    [
        typeof(FeedItem).Assembly,
        typeof(Dispatcher).Assembly,
        typeof(FeedDbContext).Assembly,
    ];

    [Fact]
    public void FeedModuleDependsOnIngestionOnlyThroughFeedEntryDiscovered()
    {
        var architecture = new ArchLoader().LoadAssemblies(Layers).Build();

        var feedTypes = ArchRuleDefinition.Types()
            .That().ResideInNamespaceMatching(@"^AriadnevFeed\.(Domain|Application|Infrastructure)\.Feed(\.|$)");

        var disallowedIngestionTypes = ArchRuleDefinition.Types()
            .That().ResideInNamespaceMatching(@"^AriadnevFeed\.(Domain|Application|Infrastructure)\.Ingestion(\.|$)")
            .And().AreNot(typeof(FeedEntryDiscovered));

        ArchRuleDefinition.Types()
            .That().Are(feedTypes)
            .Should().NotDependOnAny(disallowedIngestionTypes)
            .Check(architecture);
    }

    [Fact]
    public void FeedDbContextMapsOnlyFeedSchemaTables()
    {
        var discovered = DatabaseMigrator.DiscoverContexts(typeof(FeedDbContext).Assembly);
        Assert.Contains(typeof(FeedDbContext), discovered);
        Assert.Equal("feed", FeedDbContext.Schema);

        var options = new DbContextOptionsBuilder<FeedDbContext>()
            .UseNpgsql(config => config.MigrationsHistoryTable("__ef_migrations", FeedDbContext.Schema))
            .Options;
        using var context = new FeedDbContext(options);

        Assert.Equal("feed", context.Model.GetDefaultSchema());
        var mappedTables = context.Model.GetEntityTypes()
            .Where(entity => entity.GetTableName() is not null)
            .Select(entity => (Schema: entity.GetSchema(), Table: entity.GetTableName()!))
            .OrderBy(entry => entry.Table, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal([("feed", "items"), ("feed", "sources")], mappedTables);
    }

    [Fact]
    public void FeedApplicationViewsStayFreeOfHttpAndHypermediaTypes()
    {
        var architecture = new ArchLoader()
            .LoadAssemblies([typeof(FeedItemView).Assembly, typeof(AriadnevFeed.Api.ApiHost).Assembly])
            .Build();

        var feedApplicationTypes = ArchRuleDefinition.Types()
            .That().ResideInNamespaceMatching(@"^AriadnevFeed\.Application\.Feed(\.|$)");

        var apiTypes = ArchRuleDefinition.Types()
            .That().ResideInAssembly(typeof(AriadnevFeed.Api.ApiHost).Assembly);

        ArchRuleDefinition.Types()
            .That().Are(feedApplicationTypes)
            .Should().NotDependOnAny(apiTypes)
            .Check(architecture);
    }
}
