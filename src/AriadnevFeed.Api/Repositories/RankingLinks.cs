using System.Text.Json.Serialization;
using AriadnevFeed.Api.Hypermedia;

namespace AriadnevFeed.Api.Repositories;

public sealed record RankingLinks(
    [property: JsonRequired] Link Self,
    [property: JsonRequired] Link Repository,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Link? Next = null);
