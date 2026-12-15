using System.Text.Json.Serialization;

namespace AriadnevFeed.Api.Repositories;

public sealed record RankingEmbedded(
    [property: JsonRequired] IReadOnlyList<RankingEntry> Entries);
