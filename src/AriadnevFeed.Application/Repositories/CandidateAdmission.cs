using AriadnevFeed.Application.Platform;
using AriadnevFeed.Domain.Repositories;

namespace AriadnevFeed.Application.Repositories;

/// <summary>
/// Turns candidates into tracked repositories without passing the cap. At the cap a new candidate takes the
/// place of the slowest growing repository that may give it up, which keeps its history and stops being read.
/// </summary>
public sealed class CandidateAdmission(IRepositoryStore store, IAfterCommit afterCommit)
{
    public async Task AdmitAsync(
        IReadOnlyList<GitHubRepositoryData> candidates,
        DiscoverySource source,
        AdmissionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(context);

        var eligible = new List<GitHubRepositoryData>(candidates.Count);
        foreach (var candidate in candidates.DistinctBy(candidate => candidate.NodeId, StringComparer.Ordinal))
        {
            if (DiscoveryCriteria.Rejection(candidate, context.ExcludedKeys) is { } reason)
            {
                Count(source, "skipped", reason);
            }
            else
            {
                eligible.Add(candidate);
            }
        }

        if (eligible.Count == 0)
        {
            return;
        }

        await store.LockAdmissionAsync(cancellationToken).ConfigureAwait(false);
        var tracked = await store
            .FindTrackedNodeIdsAsync([.. eligible.Select(candidate => candidate.NodeId)], cancellationToken)
            .ConfigureAwait(false);
        var today = DateOnly.FromDateTime(context.Now.UtcDateTime);
        var fresh = context.Criteria.InAdmissionOrder(eligible.Where(candidate => !tracked.Contains(candidate.NodeId)), today);
        if (fresh.Count == 0)
        {
            return;
        }

        var taken = await store
            .CountPlacesTakenAsync(context.Now.AddDays(-SnapshotRetention.GoneDays), cancellationToken)
            .ConfigureAwait(false);
        var places = Math.Max(context.Criteria.Cap - taken, 0);
        if (fresh.Count > places)
        {
            places += await DisplaceAsync(fresh.Count - places, source, context, today, cancellationToken)
                .ConfigureAwait(false);
        }

        for (var index = 0; index < fresh.Count; index++)
        {
            if (index >= places)
            {
                Count(source, "skipped", "at_capacity");
                continue;
            }

            var repository = TrackedRepository.Track(
                Guid.CreateVersion7(), fresh[index].NodeId, fresh[index].Metadata, source, context.Now);
            await store.AddAsync(repository, cancellationToken).ConfigureAwait(false);
            Count(source, "admitted");
        }
    }

    private async Task<int> DisplaceAsync(
        int wanted,
        DiscoverySource source,
        AdmissionContext context,
        DateOnly today,
        CancellationToken cancellationToken)
    {
        var standings = await store
            .ListStandingsAsync(
                today.AddDays(-context.Eviction.DisplaceAfterDays),
                today.AddDays(-context.Eviction.GainWindowDays),
                today.AddDays(-1),
                cancellationToken)
            .ConfigureAwait(false);
        var displaced = context.Eviction.SelectToDisplace(standings, wanted, today);
        if (displaced.Count > 0)
        {
            await store.PauseAsync(displaced, context.Now, cancellationToken).ConfigureAwait(false);
            for (var index = 0; index < displaced.Count; index++)
            {
                Count(source, "displaced");
            }
        }

        return displaced.Count;
    }

    // Counted only once the work is committed.
    private void Count(DiscoverySource source, string outcome, string? reason = null) =>
        afterCommit.Run(() => RepositoriesTelemetry.RecordCandidate(source.ToKey(), outcome, reason));
}
