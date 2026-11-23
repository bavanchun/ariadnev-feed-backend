using System.Text.Json.Serialization;
using AriadnevFeed.Api.Hypermedia;

namespace AriadnevFeed.Api.Feed;

public sealed record FeedSourceLinks(
    [property: JsonRequired] Link Site);
