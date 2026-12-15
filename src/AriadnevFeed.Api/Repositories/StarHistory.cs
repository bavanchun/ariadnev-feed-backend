using System.Text.Json.Serialization;
using AriadnevFeed.Api.Hypermedia;

namespace AriadnevFeed.Api.Repositories;

public sealed record StarHistory(
    [property: JsonRequired] string FullName,
    [property: JsonRequired] DateOnly From,
    [property: JsonRequired] DateOnly To,
    [property: JsonRequired] IReadOnlyList<StarHistoryPoint> Points,
    [property: JsonRequired] DateOnly TrackedSince,
    [property: JsonPropertyName("_links"), JsonRequired] StarHistoryLinks Links) : IHalResource
{
    object IHalResource.Links => Links;
}
