using System.Text.Json.Serialization;
using AriadnevFeed.Api.Hypermedia;

namespace AriadnevFeed.Api.Feed;

public sealed record FeedSource(
    [property: JsonRequired] Guid Id,
    [property: JsonRequired] string Name,
    [property: JsonRequired] string SiteUrl,
    [property: JsonPropertyName("_links"), JsonRequired] FeedSourceLinks Links) : IHalResource
{
    object IHalResource.Links => Links;
}
