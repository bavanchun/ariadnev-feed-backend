using AriadnevFeed.Application.Platform;
using AriadnevFeed.Domain.Repositories;

namespace AriadnevFeed.Application.Repositories;

public sealed class ImportArchiveCandidatesHandler(CandidateAdmission admission, IAfterCommit afterCommit)
    : ICommandHandler<ImportArchiveCandidates>
{
    public Task HandleAsync(ImportArchiveCandidates command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        var candidates = new List<GitHubRepositoryData>(command.Resolved.Count);
        foreach (var outcome in command.Resolved)
        {
            if (outcome.Repository is not { } repository)
            {
                Skip("unresolved");
            }
            else if (repository.Metadata.Stars < command.Context.Criteria.ArchiveMinimumStars)
            {
                Skip("below_star_floor");
            }
            else
            {
                candidates.Add(repository);
            }
        }

        return admission.AdmitAsync(candidates, DiscoverySource.Archive, command.Context, cancellationToken);
    }

    private void Skip(string reason) =>
        afterCommit.Run(() => RepositoriesTelemetry.RecordCandidate(DiscoverySource.Archive.ToKey(), "skipped", reason));
}
