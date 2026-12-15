using AriadnevFeed.Application;
using AriadnevFeed.Application.Repositories;
using AriadnevFeed.Application.Repositories.Queries;
using AriadnevFeed.Infrastructure.Repositories;
using Microsoft.Extensions.Options;

namespace AriadnevFeed.Api.Repositories.Live;

/// <summary>
/// Looks for a newer ranking publication once per poll interval and hands it to the open streams. One query per
/// instance, whatever the number of streams; a failed poll is logged and counted, and the next one runs as usual.
/// </summary>
public sealed partial class RankingPublicationWatcher(
    IServiceScopeFactory scopes,
    RankingEventHub hub,
    IOptions<RepositoryLiveOptions> options,
    TimeProvider clock,
    ILogger<RankingPublicationWatcher> logger) : BackgroundService
{
    private DateOnly? _latest;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.Value.PollInterval, clock);
        try
        {
            do
            {
                await PollAsync(stoppingToken).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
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
                        new GetLatestPublications(1),
                        cancellationToken)
                    .ConfigureAwait(false);

                // Streams opened before the first poll compare each notice with what they already know, so the
                // first publication seen is handed over too; the streams drop it if it is not new to them.
                if (latest.Count > 0 && (_latest is null || latest[0].AsOf > _latest))
                {
                    _latest = latest[0].AsOf;
                    hub.Publish(latest[0]);
                }
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            RepositoriesTelemetry.LiveWatchFailures.Add(1);
            LogPollFailed(logger, exception);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Looking for a new ranking publication failed; the next poll retries")]
    private static partial void LogPollFailed(ILogger logger, Exception exception);
}
