using AriadnevFeed.Infrastructure.Ingestion;
using AriadnevFeed.Infrastructure.Persistence;
using AriadnevFeed.Infrastructure.Platform;
using AriadnevFeed.Tests.Support;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace AriadnevFeed.Ingestion.IntegrationTests.Ingestion;

public sealed class IngestionConfigurationTests(PlatformContainers platform) : IClassFixture<PlatformContainers>
{
    [Fact]
    public async Task DefaultConfigurationShipsWithEmptySourcesAndStartsCleanly()
    {
        using var timeLimit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeLimit.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeLimit.Token;

        await using var host = IngestionHost.Build(["--environment", Environments.Production], app =>
        {
            app.Configuration.AddInMemoryCollection(platform.ConnectionSettings);
            app.WebHost.UseUrls("http://127.0.0.1:0");
        });

        await host.StartAsync(token);
        var options = host.Services.GetRequiredService<IOptions<IngestionOptions>>().Value;
        Assert.Empty(options.Sources);
        Assert.False(options.AllowPrivateAddresses);
        Assert.Equal(TimeSpan.FromSeconds(30), options.PollTick);
        Assert.Equal(4, options.BatchSize);
        await host.StopAsync(token);
    }

    [Theory]
    [InlineData("ApprovedOn")]
    [InlineData("Licence")]
    [InlineData("TermsUrl")]
    public async Task StartupFailsWhenConfiguredSourceLacksRequiredApprovalField(string omittedField)
    {
        var settings = new Dictionary<string, string?>(platform.ConnectionSettings, StringComparer.Ordinal)
        {
            ["Ingestion:Sources:0:Key"] = "sample-blog",
            ["Ingestion:Sources:0:Name"] = "Sample Blog",
            ["Ingestion:Sources:0:FeedUrl"] = "https://example.com/feed.xml",
            ["Ingestion:Sources:0:SiteUrl"] = "https://example.com/",
            ["Ingestion:Sources:0:Language"] = "en",
            ["Ingestion:Sources:0:PollIntervalMinutes"] = "60",
            ["Ingestion:Sources:0:ApprovedOn"] = "2026-11-23",
            ["Ingestion:Sources:0:Licence"] = "CC-BY-4.0",
            ["Ingestion:Sources:0:TermsUrl"] = "https://example.com/terms",
        };
        settings.Remove($"Ingestion:Sources:0:{omittedField}");

        await using var host = IngestionHost.Build(["--environment", Environments.Development], app =>
        {
            app.Configuration.AddInMemoryCollection(settings);
            app.WebHost.UseUrls("http://127.0.0.1:0");
        });

        var failure = await Assert.ThrowsAsync<OptionsValidationException>(() =>
            host.StartAsync(TestContext.Current.CancellationToken));
        Assert.Contains(omittedField, failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task StartupFailsWhenAllowPrivateAddressesIsEnabledOutsideDevelopment()
    {
        var settings = new Dictionary<string, string?>(platform.ConnectionSettings, StringComparer.Ordinal)
        {
            ["Ingestion:AllowPrivateAddresses"] = "true",
        };

        await using var host = IngestionHost.Build(["--environment", Environments.Production], app =>
        {
            app.Configuration.AddInMemoryCollection(settings);
            app.WebHost.UseUrls("http://127.0.0.1:0");
        });

        var failure = await Assert.ThrowsAsync<OptionsValidationException>(() =>
            host.StartAsync(TestContext.Current.CancellationToken));
        Assert.Contains("AllowPrivateAddresses", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DatabaseMigratorDiscoversAndMigratesIngestionSchema()
    {
        var contexts = DatabaseMigrator.DiscoverContexts(typeof(PlatformDbContext).Assembly);
        Assert.Contains(typeof(IngestionDbContext), contexts);
        Assert.Equal(typeof(PlatformDbContext), contexts[0]);

        await using var source = NpgsqlDataSource.Create(platform.Postgres);
        await using var sourcesCheck = source.CreateCommand("SELECT to_regclass('ingestion.sources')::text");
        await using var seenCheck = source.CreateCommand("SELECT to_regclass('ingestion.seen_entries')::text");

        Assert.Equal("ingestion.sources", await sourcesCheck.ExecuteScalarAsync(TestContext.Current.CancellationToken));
        Assert.Equal("ingestion.seen_entries", await seenCheck.ExecuteScalarAsync(TestContext.Current.CancellationToken));
    }
}
