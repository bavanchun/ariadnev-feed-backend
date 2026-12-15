using AriadnevFeed.Api.Hypermedia;

namespace AriadnevFeed.Api.Repositories;

internal static class RepositoryRouting
{
    public static RepositoryPaths Paths(HttpContext context, LinkGenerator links)
    {
        var apiRoot = links.GetPathByName(context, RootEndpoint.RouteName)
            ?? throw new InvalidOperationException("The root route was not found.");
        return new RepositoryPaths(
            (owner, name) => links.GetPathByName(context, RepositoryEndpoints.RouteName, new { owner, name })
                ?? throw new InvalidOperationException("The repository route was not found."),
            (owner, name) => links.GetPathByName(context, RepositoryEndpoints.StarHistoryRouteName, new { owner, name })
                ?? throw new InvalidOperationException("The star history route was not found."),
            period => links.GetPathByName(context, RankingEndpoints.RouteName, new { period })
                ?? throw new InvalidOperationException("The ranking route was not found."),
            RepositoryMapping.RankingTemplate(apiRoot),
            RepositoryMapping.RepositoryTemplate(apiRoot));
    }
}
