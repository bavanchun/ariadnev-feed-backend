using System.Text.Json.Serialization;
using AriadnevFeed.Api.Hypermedia;

namespace AriadnevFeed.Api.Repositories;

public sealed record Ranking(
    [property: JsonRequired] string Period,
    [property: JsonRequired] DateOnly AsOf,
    [property: JsonRequired] DateOnly WindowStart,
    [property: JsonRequired] DateTimeOffset? SnapshotAt,
    [property: JsonRequired] DateTimeOffset PublishedAt,
    [property: JsonRequired] int EligibleCount,
    [property: JsonRequired] int TrackedCount,
    [property: JsonRequired] IReadOnlyList<RankingLanguage> Languages,
    [property: JsonPropertyName("_links"), JsonRequired] RankingLinks Links,
    [property: JsonPropertyName("_embedded"), JsonRequired] RankingEmbedded Embedded) : IHalResource
{
    object IHalResource.Links => Links;

    object IHalResource.Embedded => Embedded;
}
