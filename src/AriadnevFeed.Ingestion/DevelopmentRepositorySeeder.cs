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
/// repositories and their past star counts, written through the store the sweep uses. Debug builds in
/// Development only.
/// </summary>
internal sealed partial class DevelopmentRepositorySeeder(
    IServiceScopeFactory scopeFactory,
    IOptions<RepositoriesOptions> options,
    IPartitionMaintenance partitions,
    TimeProvider clock,
    ILogger<DevelopmentRepositorySeeder> logger) : IHostedService
{
    public const string SettingKey = "Repositories:SeedDevelopmentData";

    public static void Register(IServiceCollection services, IHostEnvironment environment, IConfiguration configuration)
    {
        if (environment.IsDevelopment() && configuration.GetValue<bool>(SettingKey))
        {
            services.AddHostedService<DevelopmentRepositorySeeder>();
        }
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
