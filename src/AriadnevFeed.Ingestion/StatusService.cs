using AriadnevFeed.Application;
using AriadnevFeed.Application.Platform;
using AriadnevFeed.Contracts.Ingestion.V1;
using AriadnevFeed.Domain.Platform;
using Grpc.Core;

namespace AriadnevFeed.Ingestion;

internal sealed class StatusService(Dispatcher dispatcher) : IngestionStatus.IngestionStatusBase
{
    public override async Task<GetStatusResponse> GetStatus(GetStatusRequest request, ServerCallContext context)
    {
        var status = await dispatcher.QueryAsync<GetStatus, PlatformStatus>(new GetStatus(), context.CancellationToken).ConfigureAwait(false);
        return new GetStatusResponse { Status = status == PlatformStatus.Ready ? "ready" : "unavailable" };
    }
}
