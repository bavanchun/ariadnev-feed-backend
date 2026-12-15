using System.Text.Json.Serialization;
using AriadnevFeed.Api.Hypermedia;

namespace AriadnevFeed.Api.Repositories;

public sealed record RepositorySummary(
    [property: JsonRequired] string FullName,
    [property: JsonRequired] string Owner,
    [property: JsonRequired] string Name,
    [property: JsonRequired] string? Description,
    [property: JsonRequired] string? Language,
    [property: JsonRequired] IReadOnlyList<string> Topics,
    [property: JsonRequired] int Stars,
    [property: JsonRequired] RepositoryGains Gains,
    [property: JsonRequired] IReadOnlyList<int?>? Trend,
    [property: JsonRequired] DateOnly? TrendEndsOn,
    [property: JsonPropertyName("_links"), JsonRequired] RepositorySummaryLinks Links) : IHalResource
{
    object IHalResource.Links => Links;
}
