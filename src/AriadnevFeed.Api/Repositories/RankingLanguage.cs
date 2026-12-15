using System.Text.Json.Serialization;

namespace AriadnevFeed.Api.Repositories;

public sealed record RankingLanguage(
    [property: JsonRequired] string Language,
    [property: JsonRequired] long Gain);
