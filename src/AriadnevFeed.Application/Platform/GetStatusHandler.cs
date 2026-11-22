using AriadnevFeed.Domain.Platform;

namespace AriadnevFeed.Application.Platform;

public sealed class GetStatusHandler(IPlatformReadiness readiness) : IQueryHandler<GetStatus, PlatformStatus>
{
    public Task<PlatformStatus> HandleAsync(GetStatus query, CancellationToken cancellationToken) =>
        readiness.GetStatusAsync(cancellationToken);
}
