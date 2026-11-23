using System.Text.Json.Serialization;
using AriadnevFeed.Api.Hypermedia;

namespace AriadnevFeed.Api.Feed;

public sealed record FeedItemLinks(
    [property: JsonRequired] Link Self,
    [property: JsonRequired] Link Original,
    [property: JsonRequired] Link Collection);
