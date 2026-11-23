using System.Reflection;
using System.Xml.Linq;
using ArchUnitNET.Fluent;
using ArchUnitNET.Loader;
using ArchUnitNET.xUnitV3;
using AriadnevFeed.Api;
using AriadnevFeed.Application;
using AriadnevFeed.Contracts.Ingestion.V1;
using AriadnevFeed.Domain.Platform;
using AriadnevFeed.Infrastructure.Platform;
using AriadnevFeed.Ingestion;
using AriadnevFeed.Tests.Support;
using Xunit;

namespace AriadnevFeed.ArchitectureTests;

public sealed class LayerTests
{
    private static readonly Assembly[] Layers =
    [
        typeof(PlatformStatus).Assembly, typeof(Dispatcher).Assembly, typeof(PlatformDbContext).Assembly,
    ];

    [Theory]
    [InlineData("Domain")]
    [InlineData("Application", "Domain")]
    [InlineData("Infrastructure", "Application")]
    [InlineData("Api", "Application", "Infrastructure", "Contracts", "ServiceDefaults")]
    [InlineData("Ingestion", "Application", "Infrastructure", "Contracts", "ServiceDefaults")]
    public void ProjectReferencesOnlyPointTowardAllowedLayers(string project, params string[] allowed)
    {
        var name = "AriadnevFeed." + project;
        var manifest = XDocument.Load(Path.Combine(RepositoryRoot.Find(), "src", name, name + ".csproj"));
        var actual = manifest.Descendants("ProjectReference")
            .Select(reference => Path.GetFileNameWithoutExtension((string?)reference.Attribute("Include")))
            .Order(StringComparer.Ordinal);
        Assert.Equal(allowed.Select(dependency => "AriadnevFeed." + dependency).Order(StringComparer.Ordinal), actual);
    }

    [Fact]
    public void DomainHasNoRuntimePackage()
    {
        var manifest = XDocument.Load(Path.Combine(RepositoryRoot.Find(), "src", "AriadnevFeed.Domain", "AriadnevFeed.Domain.csproj"));
        Assert.Empty(manifest.Descendants("PackageReference"));
        Assert.Empty(manifest.Descendants("FrameworkReference"));
    }

    [Fact]
    public void GeneratedTransportTypesStayOutsideBusinessLayers()
    {
        var architecture = new ArchLoader().LoadAssemblies([.. Layers, typeof(IngestionStatus).Assembly]).Build();
        var business = ArchRuleDefinition.Types().That().ResideInAssembly(typeof(PlatformStatus).Assembly)
            .Or().ResideInAssembly(typeof(Dispatcher).Assembly);
        var wire = ArchRuleDefinition.Types().That().ResideInAssembly(typeof(IngestionStatus).Assembly);
        ArchRuleDefinition.Types().That().Are(business).Should().NotDependOnAny(wire).Check(architecture);
    }

    [Fact]
    public void ModulesCannotUseOtherModulesInternalTypes()
    {
        var architecture = new ArchLoader().LoadAssemblies(Layers).Build();
        var namespaces = Layers.SelectMany(layer =>
        {
            var prefix = layer.GetName().Name + ".";
            return layer.GetTypes().Select(type => type.Namespace)
                .Where(name => name is not null && name.StartsWith(prefix, StringComparison.Ordinal))
                .Select(name => (Module: name![prefix.Length..].Split('.')[0], Namespace: name));
        }).Distinct().ToArray();

        foreach (var source in namespaces)
        {
            foreach (var target in namespaces.Where(target => !string.Equals(target.Module, source.Module, StringComparison.Ordinal)))
            {
                var internals = ArchRuleDefinition.Types().That().ResideInNamespace(target.Namespace).And().AreInternal();
                ArchRuleDefinition.Types().That().ResideInNamespace(source.Namespace)
                    .Should().NotDependOnAny(internals).Check(architecture);
            }
        }
    }

    [Fact]
    public void BusinessLayersDoNotDependOnIdentityOrOpenIddict()
    {
        var businessAssemblies = new[] { typeof(PlatformStatus).Assembly, typeof(Dispatcher).Assembly };
        var forbiddenPrefixes = new[] { "Microsoft.AspNetCore.Identity", "OpenIddict" };

        foreach (var assembly in businessAssemblies)
        {
            var referencedAssemblies = assembly.GetReferencedAssemblies()
                .Select(reference => reference.Name ?? string.Empty)
                .ToArray();
            foreach (var prefix in forbiddenPrefixes)
            {
                Assert.DoesNotContain(
                    referencedAssemblies,
                    name => name.StartsWith(prefix, StringComparison.Ordinal));
            }
        }

        var architecture = new ArchLoader().LoadAssemblies(businessAssemblies).Build();
        var business = ArchRuleDefinition.Types().That().ResideInAssembly(typeof(PlatformStatus).Assembly)
            .Or().ResideInAssembly(typeof(Dispatcher).Assembly);
        ArchRuleDefinition.Types().That().Are(business).Should().NotDependOnAnyTypesThat()
            .ResideInNamespaceMatching(@"^(Microsoft\.AspNetCore\.Identity|OpenIddict)(\.|$)")
            .Check(architecture);
    }
}
