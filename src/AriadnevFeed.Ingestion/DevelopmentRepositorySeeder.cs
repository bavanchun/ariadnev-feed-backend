#if DEBUG
using System.Net.Http.Json;
using AriadnevFeed.Application;
using AriadnevFeed.Application.Repositories;
using AriadnevFeed.Domain.Repositories;
using AriadnevFeed.Infrastructure.Persistence;
using AriadnevFeed.Infrastructure.Repositories;
using Microsoft.Extensions.Options;

namespace AriadnevFeed.Ingestion;

/// <summary>
/// Gives a local environment the history it would otherwise have to wait 40 days for: the GitHub stand-in's
/// repositories and their past star counts, written through the store the sweep uses. On request it adds one
/// further day and ranks it, so a publication can be watched arriving. Debug builds in Development only.
/// </summary>
internal sealed partial class DevelopmentRepositorySeeder(
    IServiceScopeFactory scopeFactory,
    IOptions<RepositoriesOptions> options,
    IPartitionMaintenance partitions,
    TimeProvider clock,
    ILogger<DevelopmentRepositorySeeder> logger) : IHostedService
{
    public const string SettingKey = "Repositories:SeedDevelopmentData";
    public const string NextDayPath = "/development/repositories/next-day";

    public static void Register(IServiceCollection services, IHostEnvironment environment, IConfiguration configuration)
    {
        if (IsActive(environment, configuration))
        {
            services.AddHostedService<DevelopmentRepositorySeeder>();
        }
    }

    /// <summary>Serves the next-day request on the loopback health listener, when the seeder is active.</summary>
    public static void MapNextDay(WebApplication app)
    {
        if (!IsActive(app.Environment, app.Configuration) ||
            app.Configuration.GetValue<int?>("HealthPort") is not { } healthPort)
        {
            return;
        }

        app.MapPost(NextDayPath, async (HttpContext context) =>
        {
            if (context.Connection.LocalPort != 0 && context.Connection.LocalPort != healthPort)
            {
                return Results.NotFound();
            }

            var seeder = ActivatorUtilities.CreateInstance<DevelopmentRepositorySeeder>(context.RequestServices);
            var asOf = await seeder.AddNextDayAsync(context.RequestAborted).ConfigureAwait(false);
            await ActivatorUtilities.CreateInstance<RepositoryCollectionService>(context.RequestServices)
                .RankAsync(asOf, context.RequestAborted)
                .ConfigureAwait(false);
            return Results.Ok(new { asOf });
        });
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var history = await ReadHistoryAsync(cancellationToken).ConfigureAwait(false);
        var firstDay = today.AddDays(-history.Max(series => series.Stars.Count));
        var missing = await partitions.EnsureAsync(firstDay, today.AddMonths(2), cancellationToken).ConfigureAwait(false);
        if (missing.Count > 0)
        {
            throw new InvalidOperationException("The star snapshot partitions for the seeded history could not be created.");
        }

        var scope = scopeFactory.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var services = scope.ServiceProvider;
            var reader = services.GetRequiredService<IGitHubRepositoryReader>();
            var outcomes = await reader
                .ReadByNodeIdsAsync([.. history.Select(series => new GitHubNodeReference(series.NodeId))], cancellationToken)
                .ConfigureAwait(false);
            var store = services.GetRequiredService<IRepositoryStore>();
            await services.GetRequiredService<UnitOfWork>()
                .ExecuteAsync(
                    token => SeedAsync(store, history, outcomes, today, now, token),
                    cancellationToken)
                .ConfigureAwait(false);
        }

        LogSeeded(logger, history.Count);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// Writes star counts for the day after the latest one published, or after today: each repository goes on
    /// growing as it did on the last day of its seeded history.
    /// </summary>
    private async Task<DateOnly> AddNextDayAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var history = (await ReadHistoryAsync(cancellationToken).ConfigureAwait(false))
            .ToDictionary(series => series.NodeId, series => series.Stars, StringComparer.Ordinal);

        var scope = scopeFactory.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var services = scope.ServiceProvider;
            var latest = await services.GetRequiredService<IRankingStore>()
                .FindLatestPublicationAsync(cancellationToken)
                .ConfigureAwait(false);
            var day = (latest is { AsOf: var published } && published > today ? published : today).AddDays(1);
            var missing = await partitions.EnsureAsync(day, day, cancellationToken).ConfigureAwait(false);
            if (missing.Count > 0)
            {
                throw new InvalidOperationException("The star snapshot partition for the next day could not be created.");
            }

            var targets = (await services.GetRequiredService<IRepositoryStore>()
                    .ListSweepTargetsAsync(day, now, Guid.Empty, int.MaxValue, cancellationToken)
                    .ConfigureAwait(false))
                .Where(target => history.ContainsKey(target.NodeId))
                .ToArray();
            var outcomes = await services.GetRequiredService<IGitHubRepositoryReader>()
                .ReadByNodeIdsAsync(
                    [.. targets.Select(target => new GitHubNodeReference(target.NodeId, target.KnownName))],
                    cancellationToken)
                .ConfigureAwait(false);
            var daysAhead = day.DayNumber - today.DayNumber;
            await services.GetRequiredService<Dispatcher>()
                .SendAsync(
                    new RecordSnapshotBatch(
                        day,
                        now,
                        [
                            .. targets.Zip(outcomes, (target, outcome) =>
                                new SweepReading(target, Grown(outcome, history[target.NodeId], daysAhead))),
                        ]),
                    cancellationToken)
                .ConfigureAwait(false);
            return day;
        }
    }

    private static bool IsActive(IHostEnvironment environment, IConfiguration configuration) =>
        environment.IsDevelopment() && configuration.GetValue<bool>(SettingKey);

    private static GitHubReadOutcome Grown(GitHubReadOutcome outcome, IReadOnlyList<int> series, int daysAhead)
    {
        if (outcome.Repository is not { } repository)
        {
            return outcome;
        }

        var stars = Math.Max(0, repository.Metadata.Stars + ((series[^1] - series[^2]) * daysAhead));
        return outcome with { Repository = repository with { Metadata = repository.Metadata with { Stars = stars } } };
    }

    private static async Task SeedAsync(
        IRepositoryStore store,
        IReadOnlyList<StarHistory> history,
        IReadOnlyList<GitHubReadOutcome> outcomes,
        DateOnly today,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await store.LockAdmissionAsync(cancellationToken).ConfigureAwait(false);
        var tracked = await store
            .FindTrackedNodeIdsAsync([.. history.Select(series => series.NodeId)], cancellationToken)
            .ConfigureAwait(false);
        foreach (var (series, outcome) in history.Zip(outcomes))
        {
            if (outcome.Repository is not { } repository || tracked.Contains(repository.NodeId) ||
                DiscoveryCriteria.Rejection(repository, new HashSet<string>(StringComparer.Ordinal)) is not null)
            {
                continue;
            }

            var days = series.Stars.Count;
            var added = TrackedRepository.Track(
                Guid.CreateVersion7(), repository.NodeId, repository.Metadata, DiscoverySource.Seed, now.AddDays(-days));
            await store.AddAsync(added, cancellationToken).ConfigureAwait(false);
            await store
                .AddSnapshotsAsync(
                    [
                        .. series.Stars.Select((stars, index) => new StarCount(
                            added.Id, today.AddDays(index - days), now.AddDays(index - days), stars, repository.Metadata.Forks)),
                    ],
                    cancellationToken)
                .ConfigureAwait(false);

            // Read through yesterday, so today's sweep still reads it.
            await store
                .RecordReadingAsync(added.Id, repository.Metadata, today.AddDays(-1), now, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task<IReadOnlyList<StarHistory>> ReadHistoryAsync(CancellationToken cancellationToken)
    {
        // Only the stand-in serves this; its address is the configured GitHub address in Development.
        using var client = new HttpClient();
        var address = new Uri(new Uri(options.Value.GitHub.ApiBaseUrl, UriKind.Absolute), "development/star-history");
        return await client.GetFromJsonAsync<IReadOnlyList<StarHistory>>(address, cancellationToken).ConfigureAwait(false)
            is { Count: > 0 } history
                ? history
                : throw new InvalidOperationException("The GitHub stand-in served no star history.");
    }

    /// <summary>Daily star counts, oldest first, ending yesterday.</summary>
    private sealed record StarHistory(string NodeId, IReadOnlyList<int> Stars);

    [LoggerMessage(Level = LogLevel.Information, Message = "Seeded star history for {Count} stand-in repositories")]
    private static partial void LogSeeded(ILogger logger, int count);
}
#endif
