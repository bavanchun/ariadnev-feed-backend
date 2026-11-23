using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace AriadnevFeed.ServiceDefaults;

internal sealed class ReadinessReportCache(HealthCheckService health, TimeProvider clock) : IDisposable
{
    private static readonly TimeSpan CacheDuration = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private CachedReport? _cached;

    public async ValueTask<HealthReport> GetReportAsync(CancellationToken cancellationToken)
    {
        var existing = Volatile.Read(ref _cached);
        if (existing is not null && clock.GetUtcNow() < existing.ExpiresAt)
        {
            return existing.Report;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            existing = Volatile.Read(ref _cached);
            var now = clock.GetUtcNow();
            if (existing is not null && now < existing.ExpiresAt)
            {
                return existing.Report;
            }

            var report = await health.CheckHealthAsync(HealthEndpoints.IsReadyCheck, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _cached, new CachedReport(report, clock.GetUtcNow().Add(CacheDuration)));
            return report;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();

    private sealed record CachedReport(HealthReport Report, DateTimeOffset ExpiresAt);
}
