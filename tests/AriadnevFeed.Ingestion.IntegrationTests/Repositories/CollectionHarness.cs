using System.Globalization;
using AriadnevFeed.Ingestion.IntegrationTests.Feed;
using AriadnevFeed.Tests.GitHubStandIn;
using AriadnevFeed.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Xunit;

namespace AriadnevFeed.Ingestion.IntegrationTests.Repositories;

/// <summary>
/// The Ingestion host's collection jobs over an emptied repositories schema, a GitHub stand-in and a clock
/// the test sets. The host is built as in production but not started; the test runs the ticks.
/// </summary>
internal sealed class CollectionHarness : IAsyncDisposable
{
    private readonly WebApplication _app;

    private CollectionHarness(
        WebApplication app, GitHubStandInServer standIn, MutableTimeProvider clock, NpgsqlDataSource database)
    {
        _app = app;
        StandIn = standIn;
        Clock = clock;
        Database = database;
        Service = ActivatorUtilities.CreateInstance<RepositoryCollectionService>(app.Services);
    }

    public GitHubStandInServer StandIn { get; }

    public MutableTimeProvider Clock { get; }

    public NpgsqlDataSource Database { get; }

    public RepositoryCollectionService Service { get; }

    public IServiceProvider Services => _app.Services;

    public IEnumerable<RouteEndpoint> Routes =>
        ((IEndpointRouteBuilder)_app).DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>();

    public DateOnly Today => DateOnly.FromDateTime(Clock.GetUtcNow().UtcDateTime);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>Noon of the real day, where the migration's partitions are and no tick crosses midnight.</summary>
    public static DateTimeOffset Noon() => new(DateTimeOffset.UtcNow.UtcDateTime.Date.AddHours(12), TimeSpan.Zero);

    public static async Task<CollectionHarness> CreateAsync(
        PlatformContainers platform,
        IReadOnlyDictionary<string, string?>? overrides = null,
        IReadOnlyList<StandInRepository>? repositories = null,
        bool empty = true,
        string[]? args = null)
    {
        var database = NpgsqlDataSource.Create(platform.Postgres);
        if (empty)
        {
            await ExecuteAsync(
                database,
                """
                TRUNCATE repositories.ranking_entries, repositories.ranking_runs, repositories.ranking_publications,
                    repositories.star_snapshots, repositories.repository_aliases, repositories.job_runs,
                    repositories.repositories
                """).ConfigureAwait(false);
        }

        var standIn = await GitHubStandInServer.StartAsync(cancellationToken: Token).ConfigureAwait(false);
        standIn.State.Repositories = repositories ?? RepositoryFixtures.All;
        var clock = new MutableTimeProvider(Noon());
        var settings = new Dictionary<string, string?>(platform.ConnectionSettings, StringComparer.Ordinal)
        {
            ["Repositories:Collection:Enabled"] = "true",
            ["Repositories:GitHub:ApiBaseUrl"] = standIn.BaseUri.ToString(),
            ["Repositories:GitHub:Token"] = standIn.State.ApiToken,
            ["Repositories:GitHub:AllowPrivateAddresses"] = "true",
            ["Repositories:Archive:BaseUrl"] = new Uri(standIn.BaseUri, "gharchive/").ToString(),
            ["Repositories:Archive:AllowPrivateAddresses"] = "true",
        };
        foreach (var (key, value) in overrides ?? new Dictionary<string, string?>(StringComparer.Ordinal))
        {
            settings[key] = value;
        }

        var app = IngestionHost.Build(
            [
                "--environment=Development",
                .. args ?? [],
            ],
            builder =>
            {
                builder.Configuration.AddInMemoryCollection(settings);
                builder.Services.AddSingleton<TimeProvider>(clock);
                builder.Services.DisableBackgroundPolling();
            });
        return new CollectionHarness(app, standIn, clock, database);
    }

    public Task RunAsync(CancellationToken? cancellationToken = null) =>
        Service.RunDueJobsAsync(cancellationToken ?? Token);

    public static StandInRepository Repository(int number, int stars = 1000, DateTimeOffset? createdAt = null) => new(
        string.Create(CultureInfo.InvariantCulture, $"R_test_{number}"),
        "test-owner",
        string.Create(CultureInfo.InvariantCulture, $"project-{number}"),
        null,
        "Go",
        ["cli"],
        "MIT",
        null,
        Fork: false,
        Archived: false,
        Disabled: false,
        Mirror: null,
        stars,
        Forks: 1,
        createdAt ?? new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));

    public Task ExecuteAsync(string sql) => ExecuteAsync(Database, sql);

    /// <summary>Leaves a repository as upkeep would after it was tracked for 70 days without growing.</summary>
    public Task PauseAsync(string name) => ExecuteAsync(
        $"UPDATE repositories.repositories SET state = 'paused', first_tracked_on = current_date - 70 WHERE name = '{name}'");

    /// <summary>The first column of each row, as text.</summary>
    public async Task<string[]> ReadAsync(string sql)
    {
        var command = Database.CreateCommand(sql);
        await using (command.ConfigureAwait(false))
        {
            var reader = await command.ExecuteReaderAsync(Token).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                var values = new List<string>();
                while (await reader.ReadAsync(Token).ConfigureAwait(false))
                {
                    values.Add(reader.IsDBNull(0) ? "null" : Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture)!);
                }

                return [.. values];
            }
        }
    }

    public async Task<string> ScalarAsync(string sql) => Assert.Single(await ReadAsync(sql).ConfigureAwait(false));

    public Task<string> JobAsync(string job) => ScalarAsync(
        $"SELECT outcome FROM repositories.job_runs WHERE job = '{job}' ORDER BY run_key DESC LIMIT 1");

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync().ConfigureAwait(false);
        await StandIn.DisposeAsync().ConfigureAwait(false);
        await Database.DisposeAsync().ConfigureAwait(false);
    }

    private static async Task ExecuteAsync(NpgsqlDataSource database, string sql)
    {
        var command = database.CreateCommand(sql);
        await using (command.ConfigureAwait(false))
        {
            await command.ExecuteNonQueryAsync(Token).ConfigureAwait(false);
        }
    }
}
