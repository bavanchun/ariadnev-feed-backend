using System.Text.Json.Serialization;
using AriadnevFeed.Api.Hypermedia;

namespace AriadnevFeed.Api.Feed;

public sealed record FeedItemCollectionResource(
    [property: JsonRequired] int PageSize,
    [property: JsonPropertyName("_links"), JsonRequired] FeedItemCollectionLinks Links,
    [property: JsonPropertyName("_embedded"), JsonRequired] FeedItemCollectionEmbedded Embedded) : IHalResource
{
    object IHalResource.Links => Links;

    object IHalResource.Embedded => Embedded;
}
