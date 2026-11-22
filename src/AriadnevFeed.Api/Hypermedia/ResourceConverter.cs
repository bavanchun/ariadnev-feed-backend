using System.Text.Json;
using System.Text.Json.Serialization;

namespace AriadnevFeed.Api.Hypermedia;

internal sealed class ResourceConverter(bool includeTemplates) : JsonConverter<Resource>
{
    private static readonly JsonSerializerOptions EnvelopeOptions = new(JsonSerializerDefaults.Web);

    public override Resource? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        JsonSerializer.Deserialize<Resource>(ref reader, EnvelopeOptions);

    public override void Write(Utf8JsonWriter writer, Resource value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WritePropertyName("_links");
        JsonSerializer.Serialize(writer, value.Links, EnvelopeOptions);
        if (value.Embedded is not null)
        {
            writer.WritePropertyName("_embedded");
            JsonSerializer.Serialize(writer, value.Embedded, options);
        }

        if (includeTemplates && value.Templates is not null)
        {
            writer.WritePropertyName("_templates");
            JsonSerializer.Serialize(writer, value.Templates, EnvelopeOptions);
        }

        writer.WriteEndObject();
    }
}
