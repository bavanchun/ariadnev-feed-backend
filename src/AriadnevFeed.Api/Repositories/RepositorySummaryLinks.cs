using System.Text.Json.Serialization;
using AriadnevFeed.Api.Hypermedia;

namespace AriadnevFeed.Api.Repositories;

public sealed record RepositorySummaryLinks(
    [property: JsonRequired] Link Self,
    [property: JsonRequired] Link Original);
