using System.Diagnostics;
using AriadnevFeed.Application;
using AriadnevFeed.Application.Ingestion;
using AriadnevFeed.Domain.Ingestion;
using AriadnevFeed.Infrastructure.Ingestion;
using Microsoft.Extensions.Options;

namespace AriadnevFeed.Ingestion;

internal sealed partial class SourcePollingService(
    IServiceScopeFactory scopeFactory,
    IOptions<IngestionOptions> options,
    TimeProvider clock,
    ILogger<SourcePollingService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var synced = false;

        while (!stoppingToken.IsCancellationRequested)
        {
            var settings = options.Value;
            try
            {
                if (!synced)
                {
                    await SyncSourcesAsync(settings, stoppingToken).ConfigureAwait(false);
                    synced = true;
                }

                await PollDueSourcesAsync(settings, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                LogPollingLoopFailure(logger, exception);
            }

            try
            {
                await Task.Delay(settings.PollTick, clock, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private async Task SyncSourcesAsync(IngestionOptions settings, CancellationToken cancellationToken)
    {
        var configured = settings.Sources
            .Select(source => new ConfiguredSource(
                source.Key,
                source.Name,
                new Uri(source.FeedUrl.Trim(), UriKind.Absolute),
                new Uri(source.SiteUrl.Trim(), UriKind.Absolute),
                source.Language,
                TimeSpan.FromMinutes(source.PollIntervalMinutes),
                source.Enabled,
                source.ExcerptPermitted,
                source.ExcerptMaxLength))
            .ToArray();

        var scope = scopeFactory.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var dispatcher = scope.ServiceProvider.GetRequiredService<Dispatcher>();
            await dispatcher.SendAsync(new SyncConfiguredSources(configured), cancellationToken).ConfigureAwait(false);
        }

        LogSourcesSynced(logger, configured.Length);
    }

    private async Task PollDueSourcesAsync(IngestionOptions settings, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var leaseDuration = ComputeClaimLeaseDuration(settings);
        IReadOnlyList<FeedSource> dueSources;

        var claimScope = scopeFactory.CreateAsyncScope();
        await using (claimScope.ConfigureAwait(false))
        {
            var store = claimScope.ServiceProvider.GetRequiredService<IFeedSourceStore>();
            dueSources = await store
                .ClaimDueAsync(now, settings.BatchSize, leaseDuration, cancellationToken)
                .ConfigureAwait(false);
        }

        foreach (var source in dueSources)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            await PollSourceAsync(source, cancellationToken).ConfigureAwait(false);
        }
    }

    internal static TimeSpan ComputeClaimLeaseDuration(IngestionOptions settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return settings.FetchTimeout * settings.BatchSize;
    }

    private async Task PollSourceAsync(FeedSource source, CancellationToken cancellationToken)
    {
        using var activity = IngestionTelemetry.StartPollActivity(source.Key);

        try
        {
            var scope = scopeFactory.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var fetcher = scope.ServiceProvider.GetRequiredService<IFeedFetcher>();
                var parser = scope.ServiceProvider.GetRequiredService<IFeedParser>();
                var dispatcher = scope.ServiceProvider.GetRequiredService<Dispatcher>();

                var fetchedAt = clock.GetUtcNow();
                var fetchResult = await fetcher.FetchAsync(source, cancellationToken).ConfigureAwait(false);
                await using (fetchResult.ConfigureAwait(false))
                {
                    await ProcessFetchResultAsync(source, fetchResult, parser, dispatcher, activity, fetchedAt, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            activity?.SetStatus(ActivityStatusCode.Error, exception.GetType().Name);
            LogSourcePollError(logger, source.Key, exception);
            await TryRecordUnexpectedFailureAsync(source, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task TryRecordUnexpectedFailureAsync(FeedSource source, CancellationToken cancellationToken)
    {
        try
        {
            var failureScope = scopeFactory.CreateAsyncScope();
            await using (failureScope.ConfigureAwait(false))
            {
                var dispatcher = failureScope.ServiceProvider.GetRequiredService<Dispatcher>();
                await dispatcher
                    .SendAsync(
                        new RecordFetchFailure(source.Id, FetchFailureKind.Transport, clock.GetUtcNow()),
                        cancellationToken)
                    .ConfigureAwait(false);
                IngestionTelemetry.RecordFetchOutcome(IngestionTelemetry.OutcomeFailed);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception recordingException)
        {
            LogFailureRecordingError(logger, source.Key, recordingException);
        }
    }

    private static async Task ProcessFetchResultAsync(
        FeedSource source,
        FeedFetchResult fetchResult,
        IFeedParser parser,
        Dispatcher dispatcher,
        Activity? activity,
        DateTimeOffset fetchedAt,
        CancellationToken cancellationToken)
    {
        switch (fetchResult.Outcome)
        {
            case FeedFetchOutcome.NotModified:
                activity?.SetTag(IngestionTelemetry.EntriesParsedAttribute, 0);
                activity?.SetTag(IngestionTelemetry.EntriesSkippedAttribute, 0);
                await dispatcher
                    .SendAsync(
                        new RecordFetchedEntries(
                            source.Id,
                            [],
                            fetchResult.ETag,
                            fetchResult.LastModified,
                            fetchedAt,
                            IsNotModified: true),
                        cancellationToken)
                    .ConfigureAwait(false);
                IngestionTelemetry.RecordFetchOutcome(IngestionTelemetry.OutcomeNotModified);
                break;

            case FeedFetchOutcome.Updated:
                await ProcessUpdatedFeedAsync(source, fetchResult, parser, dispatcher, activity, fetchedAt, cancellationToken)
                    .ConfigureAwait(false);
                break;

            default:
                var failureKind = fetchResult.FailureKind ?? FetchFailureKind.HttpStatus;
                activity?.SetStatus(ActivityStatusCode.Error, failureKind.ToString());
                await dispatcher
                    .SendAsync(new RecordFetchFailure(source.Id, failureKind, fetchedAt), cancellationToken)
                    .ConfigureAwait(false);
                IngestionTelemetry.RecordFetchOutcome(IngestionTelemetry.OutcomeFailed);
                break;
        }
    }

    private static async Task ProcessUpdatedFeedAsync(
        FeedSource source,
        FeedFetchResult fetchResult,
        IFeedParser parser,
        Dispatcher dispatcher,
        Activity? activity,
        DateTimeOffset fetchedAt,
        CancellationToken cancellationToken)
    {
        ParsedFeed parsed;
        try
        {
            parsed = parser.Parse(fetchResult.Body!, source, fetchedAt);
        }
        catch (FeedParseException)
        {
            activity?.SetStatus(ActivityStatusCode.Error, "parse_error");
            await dispatcher
                .SendAsync(new RecordFetchFailure(source.Id, FetchFailureKind.ParseError, fetchedAt), cancellationToken)
                .ConfigureAwait(false);
            IngestionTelemetry.RecordFetchOutcome(IngestionTelemetry.OutcomeFailed);
            return;
        }

        if (parsed.SkippedCount > 0)
        {
            IngestionTelemetry.EntriesSkipped.Add(parsed.SkippedCount);
        }

        activity?.SetTag(IngestionTelemetry.EntriesParsedAttribute, parsed.Entries.Count);
        activity?.SetTag(IngestionTelemetry.EntriesSkippedAttribute, parsed.SkippedCount);

        await dispatcher
            .SendAsync(
                new RecordFetchedEntries(source.Id, parsed.Entries, fetchResult.ETag, fetchResult.LastModified, fetchedAt),
                cancellationToken)
            .ConfigureAwait(false);
        IngestionTelemetry.RecordFetchOutcome(IngestionTelemetry.OutcomeUpdated);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Synchronised {SourceCount} configured feed sources")]
    private static partial void LogSourcesSynced(ILogger logger, int sourceCount);

    [LoggerMessage(Level = LogLevel.Error, Message = "Feed polling loop failed and will retry on the next tick")]
    private static partial void LogPollingLoopFailure(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Unexpected error polling feed source {SourceKey}")]
    private static partial void LogSourcePollError(ILogger logger, string sourceKey, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to record fetch failure backoff for feed source {SourceKey}")]
    private static partial void LogFailureRecordingError(ILogger logger, string sourceKey, Exception exception);
}
