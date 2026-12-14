using System.Reflection;
using ArchUnitNET.Fluent;
using ArchUnitNET.Loader;
using ArchUnitNET.xUnitV3;
using AriadnevFeed.Application;
using AriadnevFeed.Domain.Repositories;
using AriadnevFeed.Infrastructure.Repositories;
using Xunit;

namespace AriadnevFeed.ArchitectureTests;

public sealed class RepositoriesModuleTests
{
    private const string RepositoriesNamespace = @"^AriadnevFeed\.(Domain|Application|Infrastructure)\.Repositories(\.|$)";
    private const string OtherModuleNamespaces = @"^AriadnevFeed\.(Domain|Application|Infrastructure)\.(Feed|Ingestion|Identity)(\.|$)";

    private static readonly Assembly[] Layers =
    [
        typeof(TrackedRepository).Assembly,
        typeof(Dispatcher).Assembly,
        typeof(RepositoriesDbContext).Assembly,
    ];

    [Fact]
    public void RepositoriesModuleDoesNotDependOnOtherModules()
    {
        var architecture = new ArchLoader().LoadAssemblies(Layers).Build();

        ArchRuleDefinition.Types()
            .That().ResideInNamespaceMatching(RepositoriesNamespace)
            .Should().NotDependOnAnyTypesThat().ResideInNamespaceMatching(OtherModuleNamespaces)
            .Check(architecture);
    }

    [Fact]
    public void OtherModulesDoNotDependOnTheRepositoriesModule()
    {
        var architecture = new ArchLoader().LoadAssemblies(Layers).Build();

        ArchRuleDefinition.Types()
            .That().ResideInNamespaceMatching(OtherModuleNamespaces)
            .Should().NotDependOnAnyTypesThat().ResideInNamespaceMatching(RepositoriesNamespace)
            .Check(architecture);
    }
}
