using System.Net;
using AriadnevFeed.Application;
using AriadnevFeed.Application.Ingestion;
using AriadnevFeed.Infrastructure.Outbound;
using AriadnevFeed.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace AriadnevFeed.Infrastructure.Ingestion;

public static class IngestionServices
{
    public static IServiceCollection AddIngestionModule(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<IngestionOptions>()
            .Bind(configuration.GetSection(IngestionOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<IngestionOptions>, IngestionOptionsValidator>();

        services.AddModuleDbContext<IngestionDbContext>();
        services.AddScoped<IFeedSourceStore, FeedSourceStore>();
        services.AddScoped<ISeenEntryStore, SeenEntryStore>();
        services.AddSingleton<IFeedParser, SyndicationFeedParser>();

        services.AddHttpClient<IFeedFetcher, HttpFeedFetcher>((provider, client) =>
            {
                var opts = provider.GetRequiredService<IOptions<IngestionOptions>>().Value;
                client.Timeout = opts.FetchTimeout;
                HttpFeedFetcher.ConfigureClientHeaders(client);
            })
            .ConfigurePrimaryHttpMessageHandler(provider =>
            {
                var opts = provider.GetRequiredService<IOptions<IngestionOptions>>().Value;
                var allowPrivateAddresses = opts.AllowPrivateAddresses;
                return new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
                    ConnectTimeout = opts.ConnectTimeout,
                    PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                    UseCookies = false,
                    UseProxy = false,
                    ConnectCallback = (context, cancellationToken) =>
                        AddressGuard.ConnectAsync(context, allowPrivateAddresses, cancellationToken),
                };
            });

        services.AddCommand<SyncConfiguredSources, SyncConfiguredSourcesHandler>();
        services.AddCommand<RecordFetchedEntries, RecordFetchedEntriesHandler>();
        services.AddCommand<RecordFetchFailure, RecordFetchFailureHandler>();

        return services;
    }
}
