using System.Text.Json.Serialization;
using AriadnevFeed.Api.Hypermedia;

namespace AriadnevFeed.Api.Repositories;

public sealed record Repository(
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
    [property: JsonRequired] int Forks,
    [property: JsonRequired] string? Licence,
    [property: JsonRequired] string? Homepage,
    [property: JsonRequired] DateOnly TrackedSince,
    [property: JsonRequired] bool Archived,
    [property: JsonRequired] DateTimeOffset? SnapshotAt,
    [property: JsonRequired] DateTimeOffset UpdatedAt,
    [property: JsonRequired] WeeklyRank? WeeklyRank,
    [property: JsonRequired] IReadOnlyList<int?> WeeklyRankHistory,
    [property: JsonRequired] IReadOnlyList<int?> DailyNetChange,
    [property: JsonPropertyName("_links"), JsonRequired] RepositoryLinks Links,
    [property: JsonPropertyName("_embedded"), JsonRequired] RepositoryEmbedded Embedded) : IHalResource
{
    object IHalResource.Links => Links;

    object IHalResource.Embedded => Embedded;
}
