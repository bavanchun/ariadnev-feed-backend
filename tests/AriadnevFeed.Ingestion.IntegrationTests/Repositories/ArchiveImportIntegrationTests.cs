using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using AriadnevFeed.Tests.GitHubStandIn;
using AriadnevFeed.Tests.Support;
using Xunit;

namespace AriadnevFeed.Ingestion.IntegrationTests.Repositories;

public sealed class ArchiveImportIntegrationTests(PlatformContainers platform) : IClassFixture<PlatformContainers>
{
    private const string Archive = "discover-archive";

    private static readonly Dictionary<string, string?> Enabled = new(StringComparer.Ordinal)
    {
        ["Repositories:Archive:Enabled"] = "true",
    };

    [Fact]
    public async Task WatchedNamesAreResolvedAndAdmittedFromTheStarFloor()
    {
        await using var harness = await CollectionHarness.CreateAsync(platform, Enabled, []);
        var day = harness.Today.AddDays(-1);
        // Watched five times across two hours; watched four times; watched often but below the star floor.
        Add(harness, day, 3, [.. Watches("test-owner/project-1", 3), .. Watches("test-owner/project-2", 4)]);
        Add(harness, day, 17, [.. Watches("test-owner/project-1", 2), .. Watches("test-owner/project-3", 9), .. Watches("test-owner/nothing", 6)]);
        harness.StandIn.State.Repositories =
        [
            CollectionHarness.Repository(1, stars: 50),
            CollectionHarness.Repository(2),
            CollectionHarness.Repository(3, stars: 49),
        ];
        // No search finds them, so only the archive can bring them in.
        harness.StandIn.State.SearchFindsNothing = true;

        await harness.RunAsync();

        Assert.Equal(
            ["test-owner/project-1 archive"],
            await harness.ReadAsync("SELECT full_name_key || ' ' || discovered_via FROM repositories.repositories"));
        // The other 22 hours have no file: recorded, and the rest still counted.
        Assert.StartsWith(
            "succeeded failed hours: 0,1,2,4,",
            await harness.ScalarAsync($"SELECT outcome || ' ' || detail FROM repositories.job_runs WHERE job = '{Archive}'"),
            StringComparison.Ordinal);
        Assert.Equal(
            day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            await harness.ScalarAsync($"SELECT run_key FROM repositories.job_runs WHERE job = '{Archive}'"));
    }

    [Fact]
    public async Task APausedRepositoryThatIsWatchedAndHasGrownIsCollectedAgain()
    {
        var repository = CollectionHarness.Repository(1);
        await using var harness = await CollectionHarness.CreateAsync(platform, Enabled, [repository]);
        await harness.RunAsync();
        await harness.PauseAsync("project-1");

        // No search finds it any more, so only the archive can bring it back.
        harness.StandIn.State.SearchFindsNothing = true;
        harness.StandIn.State.Repositories = [repository with { Stars = 1010 }];
        harness.Clock.Advance(TimeSpan.FromDays(1));
        Add(harness, harness.Today.AddDays(-1), 3, Watches("test-owner/project-1", 5));
        await harness.RunAsync();

        Assert.Equal("active", await harness.ScalarAsync("SELECT state FROM repositories.repositories"));
        Assert.Equal("2", await harness.ScalarAsync("SELECT count(*) FROM repositories.star_snapshots"));
    }

    [Fact]
    public async Task WithTheArchiveSwitchedOffNothingIsReadFromItAndTheOtherJobsRun()
    {
        await using var harness = await CollectionHarness.CreateAsync(platform);
        Add(harness, harness.Today.AddDays(-1), 0, Watches("test-owner/project-1", 9));

        await harness.RunAsync();

        Assert.Equal("0", await harness.ScalarAsync($"SELECT count(*) FROM repositories.job_runs WHERE job = '{Archive}'"));
        Assert.Equal("succeeded", await harness.JobAsync("snapshot-sweep"));
    }

    /// <summary>
    /// The working set belongs to the whole process, so the import is measured in a process that runs nothing
    /// else: this test assembly, started again for the one explicit test below.
    /// </summary>
    [Fact]
    public async Task ADayOfFullSizeFilesIsCountedInBoundedMemory()
    {
        var token = TestContext.Current.CancellationToken;
        var host = Environment.ProcessPath!;
        var start = new ProcessStartInfo(host) { RedirectStandardOutput = true, UseShellExecute = false };
        if (string.Equals(Path.GetFileNameWithoutExtension(host), "dotnet", StringComparison.Ordinal))
        {
            start.ArgumentList.Add(typeof(ArchiveImportIntegrationTests).Assembly.Location);
        }

        foreach (var argument in new[]
                 {
                     "-method", $"{typeof(ArchiveImportIntegrationTests).FullName}.{nameof(MeasureTheImport)}",
                     "-explicit", "only", "-diagnostics", "-noColor",
                 })
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var output = await process.StandardOutput.ReadToEndAsync(token);
        await process.WaitForExitAsync(token);
        TestContext.Current.SendDiagnosticMessage(output);

        Assert.True(process.ExitCode == 0 && output.Contains("Total: 1,", StringComparison.Ordinal), output);
    }

    [Fact(Explicit = true)]
    public async Task MeasureTheImport()
    {
        await using var harness = await CollectionHarness.CreateAsync(platform, Enabled, []);
        var day = harness.Today.AddDays(-1);
        var file = FullSizeFile();
        Assert.InRange(file.Length, 5_000_000, 8_000_000);
        for (var hour = 0; hour < 24; hour++)
        {
            harness.StandIn.State.ArchiveFiles[Name(day, hour)] = file;
        }

        GC.Collect();
        using var process = Process.GetCurrentProcess();
        long peak = 0;
        using var done = new CancellationTokenSource();
        var sampling = Task.Run(
            async () =>
            {
                while (!done.IsCancellationRequested)
                {
                    process.Refresh();
                    peak = Math.Max(peak, process.WorkingSet64);
                    await Task.Delay(TimeSpan.FromMilliseconds(50), CancellationToken.None).ConfigureAwait(false);
                }
            },
            TestContext.Current.CancellationToken);

        await harness.RunAsync();
        await done.CancelAsync();
        await sampling;

        Assert.Equal(
            "succeeded null",
            await harness.ScalarAsync(
                $"SELECT outcome || ' ' || coalesce(detail, 'null') FROM repositories.job_runs WHERE job = '{Archive}'"));
        TestContext.Current.SendDiagnosticMessage(
            string.Create(CultureInfo.InvariantCulture, $"Peak working set {peak / 1_048_576} MB"));
        Assert.True(peak < 300L * 1024 * 1024, $"Peak working set was {peak / 1_048_576} MB.");
    }

    private static string Name(DateOnly day, int hour) =>
        string.Create(CultureInfo.InvariantCulture, $"{day:yyyy-MM-dd}-{hour}.json.gz");

    private static void Add(CollectionHarness harness, DateOnly day, int hour, IEnumerable<string> lines) =>
        harness.StandIn.State.ArchiveFiles[Name(day, hour)] = Compress(lines);

    private static IEnumerable<string> Watches(string repository, int count) =>
        Enumerable.Repeat(Event("WatchEvent", repository, "x"), count);

    private static string Event(string type, string repository, string filler) =>
        $$$"""{"id":"1","type":"{{{type}}}","actor":{"id":1},"repo":{"id":1,"name":"{{{repository}}}"},"payload":{"filler":"{{{filler}}}"}}""";

    private static byte[] Compress(IEnumerable<string> lines)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            foreach (var line in lines)
            {
                gzip.Write(Encoding.UTF8.GetBytes(line));
                gzip.WriteByte((byte)'\n');
            }
        }

        return output.ToArray();
    }

    /// <summary>
    /// The size of a real hourly file and more names than a day of GH Archive holds: random filler keeps it
    /// from compressing away.
    /// </summary>
    private static byte[] FullSizeFile()
    {
#pragma warning disable CA5394 // Test data, not a secret.
        var random = new Random(1);
        var bytes = new byte[150];
        return Compress(Enumerable.Range(0, 30_000).Select(index =>
        {
            random.NextBytes(bytes);
            return Event(
                index % 10 == 0 ? "WatchEvent" : "PushEvent",
                string.Create(CultureInfo.InvariantCulture, $"owner-{random.Next(5000)}/name"),
                Convert.ToHexString(bytes, 0, 100) + new string('a', 800));
        }));
#pragma warning restore CA5394
    }
}
