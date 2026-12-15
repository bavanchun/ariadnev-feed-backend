using AriadnevFeed.Api.Feed;
using AriadnevFeed.Api.Identity;
using AriadnevFeed.Api.Repositories;
using AriadnevFeed.Api.Repositories.Live;

namespace AriadnevFeed.Api.Hypermedia;

internal static class RootEndpoint
{
    internal const string RouteName = "getRoot";
    internal const string HalForms = HalNegotiation.HalForms;
    internal const string Hal = HalNegotiation.Hal;

    private static readonly CachePolicy RootCachePolicy = CachePolicy.Public(TimeSpan.FromSeconds(60));

    public static IResult Get(HttpContext context, LinkGenerator links)
    {
        var self = links.GetPathByName(context, RouteName)
            ?? throw new InvalidOperationException("The root route was not found.");
        var feedItemsPath = links.GetPathByName(context, FeedItemEndpoints.ListRouteName)
            ?? throw new InvalidOperationException("The feed item collection route was not found.");
        var mePath = links.GetPathByName(context, CurrentUserEndpoint.RouteName)
            ?? throw new InvalidOperationException("The current user route was not found.");
        var liveUpdatesPath = links.GetPathByName(context, RankingEventEndpoints.RouteName)
            ?? throw new InvalidOperationException("The ranking events route was not found.");

        var root = new RootResource(new RootLinks(
            Self: new Link(self),
            FeedItems: new Link($"{feedItemsPath}{{?cursor,limit}}", Templated: true),
            Me: new Link(mePath),
            OpenIdConfiguration: new Link(HalOpenApi.OpenIdConfigurationPath, Type: "application/json"),
            Rankings: new Link(RepositoryMapping.RankingTemplate(self), Templated: true),
            Repositories: new Link(RepositoryMapping.RepositoryTemplate(self), Templated: true),
            LiveUpdates: new Link(liveUpdatesPath, Type: RankingEventFormat.MediaType)));
        return HalResults.Ok(context, root, RootCachePolicy);
    }
}
