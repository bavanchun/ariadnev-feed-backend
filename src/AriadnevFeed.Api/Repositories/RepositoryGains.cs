using System.Text.Json.Serialization;

namespace AriadnevFeed.Api.Repositories;

public sealed record RepositoryGains(
    [property: JsonRequired] int? Day,
    [property: JsonRequired] int? Week,
    [property: JsonRequired] int? Month);
