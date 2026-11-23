using System.Text.Json;
using System.Text.Json.Serialization;

namespace AriadnevFeed.Api.Hypermedia;

public sealed record Link(
    [property: JsonRequired] string Href,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Templated = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Title = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Type = null);
