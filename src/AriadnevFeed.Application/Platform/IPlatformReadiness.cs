using AriadnevFeed.Domain.Platform;

namespace AriadnevFeed.Application.Platform;

public interface IPlatformReadiness
{
    Task<PlatformStatus> GetStatusAsync(CancellationToken cancellationToken);
}
