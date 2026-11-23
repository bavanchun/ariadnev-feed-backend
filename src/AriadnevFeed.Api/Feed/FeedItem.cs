using System.Text.Json.Serialization;
using AriadnevFeed.Api.Hypermedia;

namespace AriadnevFeed.Api.Feed;

public sealed record FeedItem(
    [property: JsonRequired] Guid Id,
    [property: JsonRequired] string Title,
    string? Excerpt,
    [property: JsonRequired] string Language,
    DateTimeOffset? PublishedAt,
    [property: JsonRequired] DateTimeOffset ListedAt,
    [property: JsonPropertyName("_links"), JsonRequired] FeedItemLinks Links,
    [property: JsonPropertyName("_embedded"), JsonRequired] FeedItemEmbedded Embedded) : IHalResource
{
    object IHalResource.Links => Links;

    object IHalResource.Embedded => Embedded;
}
