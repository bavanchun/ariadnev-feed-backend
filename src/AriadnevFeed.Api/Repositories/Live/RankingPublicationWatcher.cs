using AriadnevFeed.Application;
using AriadnevFeed.Application.Repositories;
using AriadnevFeed.Application.Repositories.Queries;
using AriadnevFeed.Infrastructure.Repositories;
using Microsoft.Extensions.Options;

namespace AriadnevFeed.Api.Repositories.Live;

/// <summary>
/// Reads the newest ranking publications once per poll interval and gives them to the hub, which tells the open
/// streams about each new one. One short query per instance, whatever the number of streams. The first read runs
/// while the host starts, so streams normally find the publications already loaded. A failed poll is logged and
/// counted, and the next one runs as usual.
/// </summary>
public sealed partial class RankingPublicationWatcher(
    IServiceScopeFactory scopes,
    RankingEventHub hub,
    IOptions<RepositoryLiveOptions> options,
    TimeProvider clock,
    ILogger<RankingPublicationWatcher> logger) : BackgroundService
{
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await PollAsync(cancellationToken).ConfigureAwait(false);
        await base.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.Value.PollInterval, clock);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await PollAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host is stopping.
        }
    }

    private async Task PollAsync(CancellationToken cancellationToken)
    {
        try
        {
            var scope = scopes.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var latest = await scope.ServiceProvider.GetRequiredService<Dispatcher>()
                    .QueryAsync<GetLatestPublications, IReadOnlyList<RankingPublicationRow>>(
                        new GetLatestPublications(GetLatestPublications.MaxTake),
                        cancellationToken)
                    .ConfigureAwait(false);
                hub.Update(latest);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            RepositoriesTelemetry.LiveWatchFailures.Add(1);
            LogPollFailed(logger, exception);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Reading the newest ranking publications failed; the next poll retries")]
    private static partial void LogPollFailed(ILogger logger, Exception exception);
}
