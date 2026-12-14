using AriadnevFeed.Domain.Repositories;

namespace AriadnevFeed.Application.Repositories;

public sealed class DiscoverFromSearchHandler(CandidateAdmission admission) : ICommandHandler<DiscoverFromSearch>
{
    public Task HandleAsync(DiscoverFromSearch command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return admission.AdmitAsync(command.Candidates, DiscoverySource.Search, command.Context, cancellationToken);
    }
}
