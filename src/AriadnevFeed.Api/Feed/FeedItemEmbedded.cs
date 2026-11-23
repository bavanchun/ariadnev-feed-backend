using System.Text.Json.Serialization;

namespace AriadnevFeed.Api.Feed;

public sealed record FeedItemEmbedded(
    [property: JsonRequired] FeedSource Source);
