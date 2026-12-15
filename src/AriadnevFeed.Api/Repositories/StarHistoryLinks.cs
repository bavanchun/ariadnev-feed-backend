using System.Text.Json.Serialization;
using AriadnevFeed.Api.Hypermedia;

namespace AriadnevFeed.Api.Repositories;

public sealed record StarHistoryLinks(
    [property: JsonRequired] Link Self,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Link? Previous = null);
