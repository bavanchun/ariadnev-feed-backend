using Microsoft.Extensions.Logging;

namespace AriadnevFeed.Application.Ingestion;

public sealed partial class RecordFetchFailureHandler(
    IFeedSourceStore sources,
    ILogger<RecordFetchFailureHandler> logger) : ICommandHandler<RecordFetchFailure>
{
    public async Task HandleAsync(RecordFetchFailure command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        var source = await sources.FindByIdAsync(command.SourceId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Feed source '{command.SourceId:D}' was not found.");

        source.ScheduleAfterFailure(command.FetchedAt);
        await sources.SaveAsync(source, cancellationToken).ConfigureAwait(false);

        LogFetchFailure(logger, source.Key, command.FailureKind, source.ConsecutiveFailures, source.NextFetchAt);
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Feed source {SourceKey} fetch failed with {FailureKind} (consecutive failures: {ConsecutiveFailures}, next fetch: {NextFetchAt})")]
    private static partial void LogFetchFailure(
        ILogger logger,
        string sourceKey,
        FetchFailureKind failureKind,
        int consecutiveFailures,
        DateTimeOffset nextFetchAt);
}
