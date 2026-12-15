using System.Text.Json.Serialization;

namespace AriadnevFeed.Api.Repositories;

/// <summary>A place in a ranking. It is part of the ranking and has no address of its own.</summary>
public sealed record RankingEntry(
    [property: JsonRequired] int Rank,
    [property: JsonRequired] int? PreviousRank,
    [property: JsonRequired] int Gain,
    [property: JsonRequired] decimal? GrowthPercent,
    [property: JsonRequired] int StarsStart,
    [property: JsonRequired] int StarsEnd,
    [property: JsonPropertyName("_embedded"), JsonRequired] RankingEntryEmbedded Embedded);
