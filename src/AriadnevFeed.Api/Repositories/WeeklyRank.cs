using System.Text.Json.Serialization;

namespace AriadnevFeed.Api.Repositories;

public sealed record WeeklyRank(
    [property: JsonRequired] int Current,
    [property: JsonRequired] int? Previous,
    [property: JsonRequired] int Eligible);
