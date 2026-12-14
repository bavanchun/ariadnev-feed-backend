using AriadnevFeed.Application.Platform;
using AriadnevFeed.Domain.Repositories;

namespace AriadnevFeed.Application.Repositories;

/// <summary>The runs of every window and the publication that announces them commit together, once per day.</summary>
public sealed class ComputeRankingsHandler(IRankingStore store, IAfterCommit afterCommit)
    : ICommandHandler<ComputeRankings>
{
    public async Task HandleAsync(ComputeRankings command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (await store.FindPublishedPeriodsAsync(command.AsOf, cancellationToken).ConfigureAwait(false) is not null ||
            !await store.HasSnapshotsAsync(command.AsOf, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        var ranked = new List<(RankingPeriod Period, int Eligible)>();
        foreach (var period in Enum.GetValues<RankingPeriod>())
        {
            // A window that reaches back before collection began has nothing to measure from.
            var baseline = RankingRules.BaselineDate(command.AsOf, period);
            if (!await store.HasSnapshotsAsync(baseline, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            var eligible = await store
                .AddRunAsync(period, command.AsOf, command.ExcludedKeys, command.Now, cancellationToken)
                .ConfigureAwait(false);
            ranked.Add((period, eligible));
        }

        if (ranked.Count == 0)
        {
            return;
        }

        await store
            .AddPublicationAsync(command.AsOf, [.. ranked.Select(run => run.Period)], command.Now, cancellationToken)
            .ConfigureAwait(false);
        var late = command.Late;
        afterCommit.Run(() =>
        {
            foreach (var (period, eligible) in ranked)
            {
                var tag = new KeyValuePair<string, object?>("period", period.ToKey());
                RepositoriesTelemetry.RankingsPublished.Add(1, tag);
                RepositoriesTelemetry.RankingEligible.Record(eligible, tag);
            }

            if (late)
            {
                RepositoriesTelemetry.RankingsLate.Add(1);
            }
        });
    }
}
