using System.Diagnostics;
using System.Globalization;
using AriadnevFeed.Application;
using AriadnevFeed.Application.Repositories;
using AriadnevFeed.Domain.Repositories;
using AriadnevFeed.Infrastructure.Repositories;
using Microsoft.Extensions.Options;

namespace AriadnevFeed.Ingestion;

/// <summary>
/// Discovers repositories, takes one star count of each a day and ranks their growth. Every job claims its run
/// before working, so a second instance does not repeat it, and resumes from what is already stored. GitHub and
/// GH Archive are always read outside any transaction.
/// </summary>
public sealed partial class RepositoryCollectionService(
    IServiceScopeFactory scopeFactory,
    IServiceProvider serviceProvider,
    IOptions<RepositoriesOptions> options,
    IJobRunStore jobs,
    IPartitionMaintenance partitions,
    TimeProvider clock,
    ILogger<RepositoryCollectionService> logger) : BackgroundService
{
    private const string PartitionJob = "ensure-partitions";
    private const string SearchJob = "discover-search";
    private const string ArchiveJob = "discover-archive";
    private const string SweepJob = "snapshot-sweep";
    private const string HousekeepingJob = "housekeeping";
    private const string RankingJob = "rank";
    private const int SweepBatchSize = 100;
    private const int AdmissionBatchSize = 100;
    private const int ArchiveStartsAtHour = 1;
    private const int PartitionMonthsAhead = 2;

    private static readonly TimeSpan Tick = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Collection.Enabled)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunDueJobsAsync(stoppingToken).ConfigureAwait(false);
                await Task.Delay(Tick, clock, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    /// <summary>Runs, in order, every job that is due now and not already done or owned by another host.</summary>
    public async Task RunDueJobsAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);

        await RunJobAsync(PartitionJob, today, RepositoriesTelemetry.MaintainSpan, EnsurePartitionsAsync, cancellationToken)
            .ConfigureAwait(false);
        await RunJobAsync(SearchJob, today, RepositoriesTelemetry.DiscoverSpan, DiscoverFromSearchAsync, cancellationToken)
            .ConfigureAwait(false);
        if (options.Value.Archive.Enabled && now.UtcDateTime.Hour >= ArchiveStartsAtHour)
        {
            await RunJobAsync(ArchiveJob, today.AddDays(-1), RepositoriesTelemetry.ArchiveSpan, ImportArchiveAsync, cancellationToken)
                .ConfigureAwait(false);
        }

        // Another host may still be searching; sweeping now would leave what it finds without today's count.
        if (await IsDoneAsync(SearchJob, today, cancellationToken).ConfigureAwait(false))
        {
            await RunJobAsync(SweepJob, today, RepositoriesTelemetry.SweepSpan, SweepAsync, cancellationToken)
                .ConfigureAwait(false);
        }

        if (await IsDoneAsync(SweepJob, today, cancellationToken).ConfigureAwait(false))
        {
            await RunJobAsync(HousekeepingJob, today, RepositoriesTelemetry.MaintainSpan, MaintainAsync, cancellationToken)
                .ConfigureAwait(false);
        }

        // Past the hour, the day is ranked even if its sweep never ended.
        if (RankingRules.IsOverdue(today, now) ||
            await IsDoneAsync(SweepJob, today, cancellationToken).ConfigureAwait(false))
        {
            await RankAsync(today, cancellationToken).ConfigureAwait(false);
        }

        await RecordPublicationAgeAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Ranks the windows ending on <paramref name="day"/>, unless that is done or owned elsewhere.</summary>
    internal Task RankAsync(DateOnly day, CancellationToken cancellationToken) =>
        RunJobAsync(RankingJob, day, RepositoriesTelemetry.RankingSpan, ComputeRankingsAsync, cancellationToken);

    private async Task RecordPublicationAgeAsync(CancellationToken cancellationToken)
    {
        try
        {
            var latest = await QueryRankingsAsync(store => store.FindLatestPublicationAsync(cancellationToken))
                .ConfigureAwait(false);
            if (latest is not null)
            {
                RepositoriesTelemetry.LastPublicationAge.Record((clock.GetUtcNow() - latest.PublishedAt).TotalSeconds);
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // A reading for a metric must not stop the jobs.
            LogPublicationAgeFailed(logger, exception);
        }
    }

    /// <summary>Whether the day's run of a job has ended, whatever its outcome.</summary>
    private async Task<bool> IsDoneAsync(string job, DateOnly day, CancellationToken cancellationToken)
    {
        try
        {
            return await jobs.IsFinishedAsync(job, RunKey(day), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogJobFailed(logger, job, RunKey(day), exception);
            return false;
        }
    }

    private async Task RunJobAsync(
        string job,
        DateOnly day,
        string spanName,
        Func<JobRun, CancellationToken, Task<JobResult>> work,
        CancellationToken cancellationToken)
    {
        var runKey = RunKey(day);
        JobClaim? claim = null;
        Activity? activity = null;
        try
        {
            claim = await jobs.TryClaimAsync(job, runKey, clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
            if (claim is null)
            {
                return;
            }

            activity = RepositoriesTelemetry.ActivitySource.StartActivity(spanName);
            activity?.SetTag(RepositoriesTelemetry.RunKeyAttribute, runKey);
            var result = await work(new JobRun(jobs, claim, clock, day), cancellationToken).ConfigureAwait(false);
            activity?.SetTag(RepositoriesTelemetry.OutcomeAttribute, result.Outcome);
            await jobs.FinishAsync(claim, result.Outcome, result.Detail, clock.GetUtcNow(), cancellationToken)
                .ConfigureAwait(false);
            LogJobFinished(logger, job, runKey, result.Outcome, result.Detail);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (claim is not null)
            {
                await TryFinishAsync(claim, JobOutcomes.Interrupted, detail: null, job, runKey).ConfigureAwait(false);
            }

            throw;
        }
        catch (Exception exception)
        {
            activity?.SetStatus(ActivityStatusCode.Error, exception.GetType().Name);
            activity?.SetTag(RepositoriesTelemetry.OutcomeAttribute, JobOutcomes.Failed);
            LogJobFailed(logger, job, runKey, exception);
            if (claim is not null)
            {
                await TryFinishAsync(claim, JobOutcomes.Failed, Describe(exception), job, runKey).ConfigureAwait(false);
            }
        }
        finally
        {
            activity?.Dispose();
        }
    }

    private async Task TryFinishAsync(JobClaim claim, string outcome, string? detail, string job, string runKey)
    {
        try
        {
            await jobs.FinishAsync(claim, outcome, detail, clock.GetUtcNow(), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // The claim goes stale and is taken over later.
            LogJobFailed(logger, job, runKey, exception);
        }
    }

    // Only the kind of failure is stored: a message could repeat something from a request.
    private static string Describe(Exception exception) =>
        exception is GitHubReadException gitHub
            ? string.Create(CultureInfo.InvariantCulture, $"GitHubReadException: {gitHub.Failure} {gitHub.StatusCode}").TrimEnd()
            : exception.GetType().Name;

    private async Task<JobResult> EnsurePartitionsAsync(JobRun run, CancellationToken cancellationToken)
    {
        var missing = await partitions
            .EnsureAsync(run.Day, run.Day.AddMonths(PartitionMonthsAhead), cancellationToken)
            .ConfigureAwait(false);
        if (missing.Count == 0)
        {
            return JobResult.Succeeded;
        }

        RepositoriesTelemetry.PartitionFailures.Add(missing.Count);
        return new JobResult(
            JobOutcomes.Failed,
            "missing partitions: " + string.Join(
                ", ",
                missing.Select(month => month.ToString("yyyy-MM", CultureInfo.InvariantCulture))));
    }

    private async Task<JobResult> DiscoverFromSearchAsync(JobRun run, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var truncated = 0;
        var scope = scopeFactory.CreateAsyncScope();
        await using var disposal = scope.ConfigureAwait(false);
        var reader = scope.ServiceProvider.GetRequiredService<IGitHubRepositoryReader>();
        foreach (var query in settings.Discovery.Queries(run.Day))
        {
            truncated += await SearchSlicer
                .ReadAsync(
                    reader,
                    query,
                    async page =>
                    {
                        await SendAsync(new DiscoverFromSearch(page, Admission()), cancellationToken).ConfigureAwait(false);
                        await run.HeartbeatAsync(cancellationToken).ConfigureAwait(false);
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }

        return truncated == 0
            ? JobResult.Succeeded
            : new JobResult(
                JobOutcomes.Succeeded,
                string.Create(CultureInfo.InvariantCulture, $"star ranges cut at 1000 results: {truncated}"));
    }

    private async Task<JobResult> ImportArchiveAsync(JobRun run, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var counter = new ArchiveWatchCounter();
        var failedHours = new List<int>();
        var scope = scopeFactory.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var archive = scope.ServiceProvider.GetRequiredService<IArchiveReader>();
            for (var hour = 0; hour < 24; hour++)
            {
                try
                {
                    await archive.ReadHourAsync(run.Day, hour, counter.CountAsync, cancellationToken).ConfigureAwait(false);
                }
                catch (ArchiveReadException exception)
                {
                    failedHours.Add(hour);
                    LogArchiveHourFailed(logger, run.Day, hour, exception);
                }

                await run.HeartbeatAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        var detail = failedHours.Count == 0 ? null : "failed hours: " + string.Join(',', failedHours);
        if (failedHours.Count == 24)
        {
            return new JobResult(JobOutcomes.Failed, detail);
        }

        var resolved = await ResolveUnknownAsync(
            counter.AtLeast(settings.Discovery.ArchiveMinimumWatchEvents), run, cancellationToken).ConfigureAwait(false);

        // The whole run is ordered before admission, so the places under the cap go to the right ones.
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        var found = resolved.Where(outcome => outcome.Repository is not null)
            .DistinctBy(outcome => outcome.Repository!.NodeId, StringComparer.Ordinal)
            .ToDictionary(outcome => outcome.Repository!.NodeId, StringComparer.Ordinal);
        var ordered = settings.Discovery
            .InAdmissionOrder(found.Values.Select(outcome => outcome.Repository!), today)
            .Select(repository => found[repository.NodeId])
            .Concat(resolved.Where(outcome => outcome.Repository is null));
        foreach (var batch in ordered.Chunk(AdmissionBatchSize))
        {
            await SendAsync(new ImportArchiveCandidates(batch, Admission()), cancellationToken).ConfigureAwait(false);
            await run.HeartbeatAsync(cancellationToken).ConfigureAwait(false);
        }

        return new JobResult(JobOutcomes.Succeeded, detail);
    }

    private async Task<List<GitHubReadOutcome>> ResolveUnknownAsync(
        IReadOnlyList<RepositoryFullName> watched,
        JobRun run,
        CancellationToken cancellationToken)
    {
        var excluded = ExcludedKeys();
        var resolved = new List<GitHubReadOutcome>();
        foreach (var batch in watched.Where(name => !excluded.Contains(name.Key)).Chunk(AdmissionBatchSize))
        {
            var known = await QueryStoreAsync(
                store => store.FindKnownNamesAsync([.. batch.Select(name => name.Key)], cancellationToken))
                .ConfigureAwait(false);
            RepositoryFullName[] unknown = [.. batch.Where(name => !known.Contains(name.Key))];
            if (unknown.Length > 0)
            {
                resolved.AddRange(await Reader().ResolveByNamesAsync(unknown, cancellationToken).ConfigureAwait(false));
                await run.HeartbeatAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        return resolved;
    }

    private async Task<JobResult> SweepAsync(JobRun run, CancellationToken cancellationToken)
    {
        var started = clock.GetTimestamp();
        var goneSince = clock.GetUtcNow().AddDays(-SnapshotRetention.GoneDays);
        var after = Guid.Empty;
        var unavailable = 0;
        var failedBatches = 0;
        while (true)
        {
            var targets = await QueryStoreAsync(
                store => store.ListSweepTargetsAsync(run.Day, goneSince, after, SweepBatchSize, cancellationToken))
                .ConfigureAwait(false);
            if (targets.Count == 0)
            {
                break;
            }

            after = targets[^1].Id;
            try
            {
                var outcomes = await Reader()
                    .ReadByNodeIdsAsync(
                        [.. targets.Select(target => new GitHubNodeReference(target.NodeId, target.KnownName))],
                        cancellationToken)
                    .ConfigureAwait(false);
                await SendAsync(
                    new RecordSnapshotBatch(
                        run.Day,
                        clock.GetUtcNow(),
                        [.. targets.Zip(outcomes, (target, outcome) => new SweepReading(target, outcome))]),
                    cancellationToken).ConfigureAwait(false);
                unavailable += outcomes.Count(outcome => outcome.Status == GitHubReadStatus.Unavailable);
            }
            // A bad token or an exhausted limit fails every later batch too, so those end the run.
            catch (GitHubReadException exception)
                when (exception.Failure is not (GitHubFailure.Unauthorized or GitHubFailure.RateLimited))
            {
                failedBatches++;
                LogSweepBatchFailed(logger, targets.Count, exception);
            }

            await run.HeartbeatAsync(cancellationToken).ConfigureAwait(false);
        }

        var coverage = await QueryStoreAsync(store => store.ReadCoverageAsync(run.Day, cancellationToken))
            .ConfigureAwait(false);
        RepositoriesTelemetry.SweepCoverage.Record(coverage.Ratio);
        RepositoriesTelemetry.SweepDuration.Record(clock.GetElapsedTime(started).TotalSeconds);
        await RecordTrackedAsync(cancellationToken).ConfigureAwait(false);

        var complete = unavailable == 0 && failedBatches == 0;
        return new JobResult(
            complete ? JobOutcomes.Succeeded : JobOutcomes.Incomplete,
            string.Create(
                CultureInfo.InvariantCulture,
                $"active={coverage.Active} snapshotted={coverage.Snapshotted} unavailable={unavailable} failed_batches={failedBatches}"));
    }

    private async Task<JobResult> MaintainAsync(JobRun run, CancellationToken cancellationToken)
    {
        await SendAsync(
            new MaintainRepositories(options.Value.Eviction, ExcludedKeys(), clock.GetUtcNow()),
            cancellationToken).ConfigureAwait(false);
        await RecordTrackedAsync(cancellationToken).ConfigureAwait(false);
        return JobResult.Succeeded;
    }

    private async Task<JobResult> ComputeRankingsAsync(JobRun run, CancellationToken cancellationToken)
    {
        if (await FindPublishedPeriodsAsync(run.Day, cancellationToken).ConfigureAwait(false) is not null)
        {
            return JobResult.Succeeded;
        }

        var coverage = await QueryRankingsAsync(
            store => store.ReadCoverageAsync(run.Day, SweepJob, RunKey(run.Day), cancellationToken))
            .ConfigureAwait(false);
        var covered = coverage.Ratio >= RankingRules.MinimumCoverage;
        var now = clock.GetUtcNow();
        var detail = string.Create(
            CultureInfo.InvariantCulture,
            $"coverage={coverage.Ratio:0.0000} active={coverage.Active} snapshotted={coverage.Snapshotted}");
        if (!covered && !RankingRules.IsOverdue(run.Day, now))
        {
            return new JobResult(JobOutcomes.Incomplete, detail);
        }

        await SendAsync(new ComputeRankings(run.Day, now, Late: !covered, ExcludedKeys()), cancellationToken)
            .ConfigureAwait(false);
        if (await FindPublishedPeriodsAsync(run.Day, cancellationToken).ConfigureAwait(false) is { } periods)
        {
            return new JobResult(JobOutcomes.Succeeded, detail + " periods=" + string.Join(',', periods));
        }

        // With no count for the day there is nothing to rank yet; without a baseline there is nothing today.
        var counted = await QueryRankingsAsync(store => store.HasSnapshotsAsync(run.Day, cancellationToken))
            .ConfigureAwait(false);
        return counted
            ? new JobResult(JobOutcomes.Succeeded, detail + " no window has a baseline")
            : new JobResult(JobOutcomes.Incomplete, detail + " no star counts");
    }

    private Task<IReadOnlyList<string>?> FindPublishedPeriodsAsync(DateOnly day, CancellationToken cancellationToken) =>
        QueryRankingsAsync(store => store.FindPublishedPeriodsAsync(day, cancellationToken));

    private async Task<T> QueryRankingsAsync<T>(Func<IRankingStore, Task<T>> query)
    {
        var scope = scopeFactory.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            return await query(scope.ServiceProvider.GetRequiredService<IRankingStore>()).ConfigureAwait(false);
        }
    }

    private async Task RecordTrackedAsync(CancellationToken cancellationToken)
    {
        var counts = await QueryStoreAsync(store => store.CountByStateAsync(cancellationToken)).ConfigureAwait(false);
        foreach (var state in Enum.GetValues<RepositoryState>())
        {
            RepositoriesTelemetry.Tracked.Record(
                counts.GetValueOrDefault(state.ToKey()),
                new KeyValuePair<string, object?>("state", state.ToKey()));
        }
    }

    private AdmissionContext Admission() =>
        new(options.Value.Discovery, options.Value.Eviction, ExcludedKeys(), clock.GetUtcNow());

    private HashSet<string> ExcludedKeys() =>
    [
        .. options.Value.ExcludedRepositories.Select(entry =>
        {
            var parts = entry.Split('/');
            return RepositoryFullName.Create(parts[0], parts[1]).Key;
        }),
    ];

    private async Task SendAsync<TCommand>(TCommand command, CancellationToken cancellationToken)
        where TCommand : ICommand
    {
        var scope = scopeFactory.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            await scope.ServiceProvider.GetRequiredService<Dispatcher>()
                .SendAsync(command, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    // The reader is a typed HTTP client: taking it anew keeps its connection handler rotating.
    private IGitHubRepositoryReader Reader() => serviceProvider.GetRequiredService<IGitHubRepositoryReader>();

    private async Task<T> QueryStoreAsync<T>(Func<IRepositoryStore, Task<T>> query)
    {
        var scope = scopeFactory.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            return await query(scope.ServiceProvider.GetRequiredService<IRepositoryStore>()).ConfigureAwait(false);
        }
    }

    private static string RunKey(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>A claimed run and the day it is for. The day comes from the run, not the clock.</summary>
    private sealed class JobRun(IJobRunStore jobs, JobClaim claim, TimeProvider clock, DateOnly day)
    {
        public DateOnly Day => day;

        public async Task HeartbeatAsync(CancellationToken cancellationToken)
        {
            if (!await jobs.HeartbeatAsync(claim, clock.GetUtcNow(), cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("Another host has taken over this job run.");
            }
        }
    }

    private sealed record JobResult(string Outcome, string? Detail = null)
    {
        public static JobResult Succeeded { get; } = new(JobOutcomes.Succeeded);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {Job} for {RunKey} finished {Outcome}. {Detail}")]
    private static partial void LogJobFinished(ILogger logger, string job, string runKey, string outcome, string? detail);

    [LoggerMessage(Level = LogLevel.Error, Message = "Job {Job} for {RunKey} failed")]
    private static partial void LogJobFailed(ILogger logger, string job, string runKey, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "GH Archive hour {Day} {Hour} could not be read")]
    private static partial void LogArchiveHourFailed(ILogger logger, DateOnly day, int hour, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A sweep batch of {Count} repositories failed")]
    private static partial void LogSweepBatchFailed(ILogger logger, int count, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The age of the last ranking publication could not be read")]
    private static partial void LogPublicationAgeFailed(ILogger logger, Exception exception);
}
