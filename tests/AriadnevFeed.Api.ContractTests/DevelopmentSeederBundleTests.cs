using AriadnevFeed.AppHost;
using AriadnevFeed.Tests.Support;
using Xunit;

namespace AriadnevFeed.Api.ContractTests;

/// <summary>Made-up star history must never reach a deployed database.</summary>
public sealed class DevelopmentSeederBundleTests
{
    private const string SeederTypeName = "DevelopmentRepositorySeeder";

    private static readonly string Root = RepositoryRoot.Find();

    [Fact]
    public void TheSeederIsCompiledIntoDebugBuildsOnly()
    {
        var ingestion = Path.Combine(Root, "src", "AriadnevFeed.Ingestion");
        var seeder = File.ReadAllLines(Path.Combine(ingestion, SeederTypeName + ".cs"))
            .Where(static line => line.Trim().Length > 0)
            .ToArray();
        Assert.Equal("#if DEBUG", seeder[0].Trim());
        Assert.Equal("#endif", seeder[^1].Trim());

        var users = Directory.EnumerateFiles(Path.Combine(Root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(static path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(static path => !string.Equals(Path.GetFileName(path), SeederTypeName + ".cs", StringComparison.Ordinal))
            .Where(static path => File.ReadAllText(path).Contains(SeederTypeName, StringComparison.Ordinal))
            .ToArray();
        Assert.NotEmpty(users);
        Assert.Empty(users.SelectMany(static path =>
            DevelopmentAdminBundleTests.MentionsOutsideDebugBlocks(path, SeederTypeName)));
    }

    [Fact]
    public void TheNextDayRouteExistsInDebugBuildsOnly()
    {
        const string Route = "development/repositories/next-day";
        var users = Directory.EnumerateFiles(Path.Combine(Root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(static path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(static path => File.ReadAllText(path).Contains(Route, StringComparison.Ordinal))
            .ToArray();

        // Only the seeder names the route, and the seeder is compiled into Debug builds only.
        Assert.Equal([SeederTypeName + ".cs"], users.Select(Path.GetFileName), StringComparer.Ordinal);
    }

    [Fact]
    public void TheDeployBundleNeverAsksForSeededData()
    {
        var files = Directory.EnumerateFiles(Path.Combine(Root, "deploy"), "*", SearchOption.AllDirectories).ToArray();
        Assert.NotEmpty(files);

        foreach (var text in files.Select(File.ReadAllText))
        {
            Assert.DoesNotContain("SeedDevelopmentData", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(StandInOptions.SeedRepositoriesFlag, text, StringComparison.OrdinalIgnoreCase);
        }
    }
}
