using System.Text.Json.Serialization;

namespace AriadnevFeed.Api.Repositories;

public sealed record RankingEntryEmbedded(
    [property: JsonRequired] RepositorySummary Repository);
