using System.Text.Json.Serialization;

namespace AriadnevFeed.Api.Hypermedia;

public sealed record Resource(
    [property: JsonPropertyName("_links"), JsonRequired] RootLinks Links,
    [property: JsonPropertyName("_embedded"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyDictionary<string, Resource>? Embedded = null,
    [property: JsonPropertyName("_templates"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyDictionary<string, Template>? Templates = null) : IHalResource
{
    object IHalResource.Links => Links;

    object? IHalResource.Embedded => Embedded;
}
