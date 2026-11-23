using System.Text.Json.Serialization;

namespace AriadnevFeed.Api.Feed;

public sealed record FeedItemCollectionEmbedded(
    [property: JsonRequired] IReadOnlyList<FeedItem> Items);
