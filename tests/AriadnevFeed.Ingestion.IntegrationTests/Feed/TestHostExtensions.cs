using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AriadnevFeed.Ingestion.IntegrationTests.Feed;

internal static class TestHostExtensions
{
    public static IServiceCollection DisableBackgroundPolling(this IServiceCollection services)
    {
        for (var i = services.Count - 1; i >= 0; i--)
        {
            var descriptor = services[i];
            if (descriptor.ServiceType == typeof(IHostedService) &&
                string.Equals(descriptor.ImplementationType?.Name, "SourcePollingService", StringComparison.Ordinal))
            {
                services.RemoveAt(i);
            }
        }

        return services;
    }
}
