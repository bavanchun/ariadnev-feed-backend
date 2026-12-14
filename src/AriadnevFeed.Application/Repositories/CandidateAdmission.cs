using AriadnevFeed.Application.Platform;
using AriadnevFeed.Domain.Repositories;

namespace AriadnevFeed.Application.Repositories;

/// <summary>
/// Turns candidates into tracked repositories without passing the cap. A paused repository that has grown again
/// is a candidate like a new one. At the cap a candidate takes the place of the slowest growing repository that
/// may give it up, which keeps its history and stops being read. A listed candidate is recorded as excluded.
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

        var (eligible, listed) = Screen(candidates, source, context);
        if (eligible.Count == 0 && listed.Count == 0)
        {
            return;
        }

        await store.LockAdmissionAsync(cancellationToken).ConfigureAwait(false);
        var tracked = await store
            .FindTrackedAsync([.. eligible.Concat(listed).Select(candidate => candidate.NodeId)], cancellationToken)
            .ConfigureAwait(false);

        // Before places are counted: excluding an active repository frees one.
        await BindExclusionsAsync(listed, tracked, source, context, cancellationToken).ConfigureAwait(false);

        var today = DateOnly.FromDateTime(context.Now.UtcDateTime);
        var admissible = context.Criteria.InAdmissionOrder(
            eligible.Where(candidate =>
                !tracked.TryGetValue(candidate.NodeId, out var known) ||
                (known.State == RepositoryState.Paused &&
                 context.Eviction.ShouldResume(known.Stars, candidate.Metadata.Stars))),
            today);
        if (admissible.Count > 0)
        {
            await GivePlacesAsync(admissible, tracked, source, context, today, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The candidates that may be tracked, and those whose name is on the exclusion list.</summary>
    private (List<GitHubRepositoryData> Eligible, List<GitHubRepositoryData> Listed) Screen(
        IReadOnlyList<GitHubRepositoryData> candidates,
        DiscoverySource source,
        AdmissionContext context)
    {
        var eligible = new List<GitHubRepositoryData>(candidates.Count);
        var listed = new List<GitHubRepositoryData>();
        foreach (var candidate in candidates.DistinctBy(candidate => candidate.NodeId, StringComparer.Ordinal))
        {
            var reason = DiscoveryCriteria.Rejection(candidate, context.ExcludedKeys);

            // A listed name is bound to its repository even when something else rejects it too, which may change.
            if (context.ExcludedKeys.Contains(candidate.Metadata.FullName.Key))
            {
                listed.Add(candidate);
                reason = "excluded";
            }

            if (reason is null)
            {
                eligible.Add(candidate);
            }
            else
            {
                Count(source, "skipped", reason);
            }
        }

        return (eligible, listed);
    }

    /// <summary>Admits new candidates and resumes paused ones, in the order given, while there are places.</summary>
    private async Task GivePlacesAsync(
        IReadOnlyList<GitHubRepositoryData> admissible,
        IReadOnlyDictionary<string, TrackedReference> tracked,
        DiscoverySource source,
        AdmissionContext context,
        DateOnly today,
        CancellationToken cancellationToken)
    {
        var taken = await store
            .CountPlacesTakenAsync(context.Now.AddDays(-SnapshotRetention.GoneDays), cancellationToken)
            .ConfigureAwait(false);
        var places = Math.Max(context.Criteria.Cap - taken, 0);
        if (admissible.Count > places)
        {
            places += await DisplaceAsync(admissible.Count - places, source, context, today, cancellationToken)
                .ConfigureAwait(false);
        }

        var resumed = new List<Guid>();
        for (var index = 0; index < admissible.Count; index++)
        {
            var candidate = admissible[index];
            if (index >= places)
            {
                Count(source, "skipped", "at_capacity");
            }
            else if (tracked.TryGetValue(candidate.NodeId, out var paused))
            {
                resumed.Add(paused.Id);
                Count(source, "resumed");
            }
            else
            {
                var repository = TrackedRepository.Track(
                    Guid.CreateVersion7(), candidate.NodeId, candidate.Metadata, source, context.Now);
                await store.AddAsync(repository, cancellationToken).ConfigureAwait(false);
                Count(source, "admitted");
            }
        }

        await store.ResumeAsync(resumed, context.Now, cancellationToken).ConfigureAwait(false);
    }

    private async Task BindExclusionsAsync(
        List<GitHubRepositoryData> listed,
        IReadOnlyDictionary<string, TrackedReference> tracked,
        DiscoverySource source,
        AdmissionContext context,
        CancellationToken cancellationToken)
    {
        var known = new List<Guid>();
        foreach (var candidate in listed)
        {
            if (!tracked.TryGetValue(candidate.NodeId, out var row))
            {
                var repository = TrackedRepository.Excluded(
                    Guid.CreateVersion7(), candidate.NodeId, candidate.Metadata, source, context.Now);
                await store.AddAsync(repository, cancellationToken).ConfigureAwait(false);
            }
            else if (row.State != RepositoryState.Excluded)
            {
                known.Add(row.Id);
            }
        }

        await store.ExcludeByIdAsync(known, context.Now, cancellationToken).ConfigureAwait(false);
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
