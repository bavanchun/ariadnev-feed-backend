using System.Diagnostics.Metrics;
using System.Globalization;
using AriadnevFeed.Application.Repositories;
using AriadnevFeed.Tests.Support;
using Xunit;

namespace AriadnevFeed.Ingestion.IntegrationTests.Repositories;

public sealed class PartitionMaintenanceTests(PlatformContainers platform) : IClassFixture<PlatformContainers>
{
    [Fact]
    public async Task EachNewMonthAddsThePartitionTwoMonthsAhead()
    {
        await using var harness = await CollectionHarness.CreateAsync(platform);
        await harness.RunAsync();
        var thisMonth = new DateOnly(harness.Today.Year, harness.Today.Month, 1);

        harness.Clock.Advance(TimeSpan.FromDays(thisMonth.AddMonths(1).DayNumber - harness.Today.DayNumber));
        await harness.RunAsync();

        var partitions = await PartitionsAsync(harness);
        Assert.Contains(Name(thisMonth.AddMonths(3)), partitions, StringComparer.Ordinal);
        Assert.Equal("succeeded", await harness.JobAsync("ensure-partitions"));
    }

    [Fact]
    public async Task APartitionThatCannotBeMadeFailsTheJobAndRaisesTheMetric()
    {
        await using var harness = await CollectionHarness.CreateAsync(platform);
        harness.Clock.Advance(TimeSpan.FromDays(400));
        var blocked = new DateOnly(harness.Today.Year, harness.Today.Month, 1).AddMonths(2);
        // A table that only takes the partition's name satisfies "IF NOT EXISTS" without being a partition.
        await harness.ExecuteAsync($"CREATE TABLE repositories.{Name(blocked)} (id int)");
        long failures = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meters) =>
        {
            if (string.Equals(instrument.Meter.Name, RepositoriesTelemetry.MeterName, StringComparison.Ordinal) &&
                string.Equals(instrument.Name, "ariadnevfeed.repositories.partition_failures", StringComparison.Ordinal))
            {
                meters.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref failures, value));
        listener.Start();

        try
        {
            await harness.RunAsync();

            Assert.Equal(1, Interlocked.Read(ref failures));
            Assert.Equal(
                $"failed missing partitions: {blocked.ToString("yyyy-MM", CultureInfo.InvariantCulture)}",
                await harness.ScalarAsync(
                    "SELECT outcome || ' ' || detail FROM repositories.job_runs WHERE job = 'ensure-partitions'"));
        }
        finally
        {
            await harness.ExecuteAsync($"DROP TABLE repositories.{Name(blocked)}");
        }
    }

    private static string Name(DateOnly month) =>
        string.Create(CultureInfo.InvariantCulture, $"star_snapshots_y{month:yyyy}m{month:MM}");

    private static Task<string[]> PartitionsAsync(CollectionHarness harness) => harness.ReadAsync(
        """
        SELECT child.relname FROM pg_inherits
        JOIN pg_class child ON child.oid = pg_inherits.inhrelid
        WHERE pg_inherits.inhparent = 'repositories.star_snapshots'::regclass
        """);
}
