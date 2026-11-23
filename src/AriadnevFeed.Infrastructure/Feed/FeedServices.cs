using AriadnevFeed.Application;
using AriadnevFeed.Application.Feed;
using AriadnevFeed.Application.Ingestion.Events;
using AriadnevFeed.Infrastructure.Persistence;
using AriadnevFeed.Infrastructure.Platform;
using Microsoft.Extensions.DependencyInjection;

namespace AriadnevFeed.Infrastructure.Feed;

public static class FeedServices
{
    public static IServiceCollection AddFeedModule(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddModuleDbContext<FeedDbContext>();
        services.AddScoped<IFeedStore, FeedStore>();
        services.AddScoped<IFeedItemReader, FeedItemReader>();
        services.AddQuery<ListFeedItems, FeedItemPage, ListFeedItemsHandler>();
        services.AddQuery<GetFeedItem, FeedItemView?, GetFeedItemHandler>();
        return services;
    }

    public static IServiceCollection AddFeedConsumer(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddIntegrationEvent<FeedEntryDiscovered, FeedEntryDiscoveredProcessor>();
        return services;
    }
}
