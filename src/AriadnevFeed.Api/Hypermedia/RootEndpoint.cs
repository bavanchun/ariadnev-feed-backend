namespace AriadnevFeed.Api.Hypermedia;

internal static class RootEndpoint
{
    internal const string HalForms = HalNegotiation.HalForms;
    internal const string Hal = HalNegotiation.Hal;

    private static readonly CachePolicy RootCachePolicy = CachePolicy.Public(TimeSpan.FromSeconds(60));

    public static IResult Get(HttpContext context, LinkGenerator links)
    {
        var self = links.GetPathByName(context, "getRoot")
            ?? throw new InvalidOperationException("The root route was not found.");
        var root = new Resource(new RootLinks(new Link(self)));
        return HalResults.Ok(context, root, RootCachePolicy);
    }
}
