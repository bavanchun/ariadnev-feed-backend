using System.Text.Json.Serialization;

namespace AriadnevFeed.Api.Hypermedia;

public sealed record RootLinks(
    [property: JsonRequired] Link Self,
    [property: JsonRequired] Link FeedItems,
    [property: JsonRequired] Link Me,
    [property: JsonPropertyName("openidConfiguration"), JsonRequired] Link OpenIdConfiguration,
    [property: JsonRequired] Link Rankings,
    [property: JsonRequired] Link Repositories,
    [property: JsonRequired] Link LiveUpdates);
