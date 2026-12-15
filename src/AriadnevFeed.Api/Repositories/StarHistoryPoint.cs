using System.Text.Json.Serialization;

namespace AriadnevFeed.Api.Repositories;

public sealed record StarHistoryPoint(
    [property: JsonRequired] DateOnly Date,
    [property: JsonRequired] int Stars);
