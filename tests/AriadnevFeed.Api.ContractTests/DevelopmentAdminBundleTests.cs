using AriadnevFeed.Api.Identity;
using AriadnevFeed.AppHost;
using AriadnevFeed.Tests.Support;
using Xunit;

namespace AriadnevFeed.Api.ContractTests;

/// <summary>
/// The development admin sign-in must never reach the production host. These checks read the
/// deploy bundle, the image build and the API source: the names they look for come from the code
/// that defines them, and each scan first proves it finds those names where they do belong.
/// </summary>
public sealed class DevelopmentAdminBundleTests
{
    private const string GrantTypeName = "DevelopmentAdminGrant";

    private static readonly string Root = RepositoryRoot.Find();

    private static string[] DevelopmentAdminMarkers() =>
    [
        IdentityOptions.DevelopmentAdminGitHubIdsKey,
        IdentityOptions.DevelopmentAdminGitHubIdsKey.Replace(":", "__", StringComparison.Ordinal),
        StandInOptions.DevelopmentAdminFlag,
        StandInOptions.GitHubStandInFlag,
        "GitHubStandIn__OfferAdmin",
        "GitHubStandIn",
    ];

    [Fact]
    public void TheAppHostIsWhereTheDevelopmentAdminSettingsLive()
    {
        var appHost = File.ReadAllText(Path.Combine(Root, "src", "AriadnevFeed.AppHost", "Program.cs"));
        var options = File.ReadAllText(Path.Combine(Root, "src", "AriadnevFeed.AppHost", "StandInOptions.cs"));
        var source = appHost + options;

        foreach (var marker in DevelopmentAdminMarkers().Where(static m => !m.Contains(':', StringComparison.Ordinal)))
        {
            Assert.Contains(marker, source, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TheDeployBundleNamesNoDevelopmentAdminSettingFlagOrStandIn()
    {
        var deploy = Path.Combine(Root, "deploy");
        var files = Directory.EnumerateFiles(deploy, "*", SearchOption.AllDirectories).ToArray();
        Assert.NotEmpty(files);

        var found = new List<string>();
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            found.AddRange(DevelopmentAdminMarkers()
                .Where(marker => text.Contains(marker, StringComparison.OrdinalIgnoreCase))
                .Select(marker => $"{Path.GetRelativePath(Root, file)}: {marker}"));
        }

        Assert.Empty(found);
    }

    [Fact]
    public void TheProductionApiServiceRunsInTheProductionEnvironment()
    {
        var lines = File.ReadAllLines(Path.Combine(Root, "deploy", "host", "compose.yaml"));
        var start = Array.FindIndex(lines, static line => string.Equals(line, "  api:", StringComparison.Ordinal));
        Assert.True(start >= 0, "compose.yaml has no api service");

        var end = Array.FindIndex(lines, start + 1, static line =>
            line.Length > 2 && line.StartsWith("  ", StringComparison.Ordinal) && !char.IsWhiteSpace(line[2]));
        var service = lines[start..(end < 0 ? lines.Length : end)];

        Assert.Contains(service, static line => string.Equals(line.Trim(), "ASPNETCORE_ENVIRONMENT: Production", StringComparison.Ordinal));
        Assert.DoesNotContain(service, static line => line.Contains("DOTNET_ENVIRONMENT", StringComparison.Ordinal));
        Assert.DoesNotContain(service, static line => line.Contains("Identity__GitHub__", StringComparison.Ordinal) &&
            line.Contains("Endpoint", StringComparison.Ordinal));
    }

    [Fact]
    public void TheApiImageIsAReleaseBuildOfTheSourceTreeOnly()
    {
        var dockerfile = File.ReadAllLines(Path.Combine(Root, "Dockerfile"));

        var copies = dockerfile.Where(static line => line.TrimStart().StartsWith("COPY ", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(copies);
        Assert.DoesNotContain(copies, static line => line.Contains("tests", StringComparison.Ordinal));

        var publish = Array.FindIndex(dockerfile, static line =>
            line.Contains("dotnet publish src/AriadnevFeed.Api/AriadnevFeed.Api.csproj", StringComparison.Ordinal));
        Assert.True(publish >= 0, "Dockerfile does not publish the API project");
        Assert.Equal("-c Release \\", dockerfile[publish + 1].Trim());
    }

    [Fact]
    public void TheGrantIsCompiledIntoDebugBuildsOnly()
    {
        var identity = Path.Combine(Root, "src", "AriadnevFeed.Api", "Identity");
        var grant = File.ReadAllLines(Path.Combine(identity, GrantTypeName + ".cs"))
            .Where(static line => line.Trim().Length > 0)
            .ToArray();
        Assert.Equal("#if DEBUG", grant[0].Trim());
        Assert.Equal("#endif", grant[^1].Trim());

        var users = Directory.EnumerateFiles(Path.Combine(Root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(static path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(static path => !string.Equals(Path.GetFileName(path), GrantTypeName + ".cs", StringComparison.Ordinal))
            .Where(static path => File.ReadAllText(path).Contains(GrantTypeName, StringComparison.Ordinal))
            .ToArray();
        Assert.NotEmpty(users);

        var outside = users.SelectMany(path => MentionsOutsideDebugBlocks(path, GrantTypeName)).ToArray();
        Assert.Empty(outside);
    }

    // Each open #if records whether its current branch is compiled only in Debug builds: the
    // branch of `#if DEBUG`, or the #else of `#if !DEBUG`. A line counts as Debug-only when any
    // enclosing branch is.
    internal static IEnumerable<string> MentionsOutsideDebugBlocks(string path, string typeName)
    {
        var branches = new Stack<(bool Debug, bool Negated)>();
        var lines = File.ReadAllLines(path);
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index].Trim();
            if (line.StartsWith("#if ", StringComparison.Ordinal))
            {
                var condition = line[4..].Trim();
                var isDebug = string.Equals(condition, "DEBUG", StringComparison.Ordinal);
                var isNotDebug = string.Equals(condition, "!DEBUG", StringComparison.Ordinal);
                branches.Push((isDebug, isNotDebug));
            }
            else if (line.StartsWith("#elif", StringComparison.Ordinal) && branches.Count > 0)
            {
                // An #elif branch is not treated as Debug-only.
                branches.Pop();
                branches.Push((false, false));
            }
            else if (line.StartsWith("#else", StringComparison.Ordinal) && branches.Count > 0)
            {
                var (_, negated) = branches.Pop();
                branches.Push((negated, false));
            }
            else if (line.StartsWith("#endif", StringComparison.Ordinal) && branches.Count > 0)
            {
                branches.Pop();
            }
            else if (!branches.Any(static branch => branch.Debug) &&
                line.Contains(typeName, StringComparison.Ordinal))
            {
                yield return $"{Path.GetRelativePath(Root, path)}:{index + 1}";
            }
        }
    }
}
