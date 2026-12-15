using System.Text.Json.Serialization;
using AriadnevFeed.Api.Hypermedia;

namespace AriadnevFeed.Api.Repositories;

public sealed record RepositoryLinks(
    [property: JsonRequired] Link Self,
    [property: JsonRequired] Link StarHistory,
    [property: JsonRequired] Link Rankings,
    [property: JsonRequired] Link Original);
