using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace AriadnevFeed.Api.Hypermedia;

public sealed class ResourceConverter(bool includeTemplates) : JsonConverterFactory
{
    public override bool CanConvert(Type typeToConvert) =>
        typeof(IHalResource).IsAssignableFrom(typeToConvert);

    public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(typeToConvert);
        ArgumentNullException.ThrowIfNull(options);

        if (typeToConvert.IsInterface || typeToConvert.IsAbstract)
        {
            return new InterfaceResourceConverter();
        }

        var converterType = typeof(TypedResourceConverter<>).MakeGenericType(typeToConvert);
        return (JsonConverter)(Activator.CreateInstance(converterType, includeTemplates, options)
            ?? throw new InvalidOperationException($"Could not create resource converter for {typeToConvert.FullName}."));
    }

    private static JsonSerializerOptions CreateInnerOptions(JsonSerializerOptions options)
    {
        var inner = new JsonSerializerOptions(options);
        for (var index = inner.Converters.Count - 1; index >= 0; index--)
        {
            if (inner.Converters[index] is ResourceConverter)
            {
                inner.Converters.RemoveAt(index);
            }
        }

        inner.MakeReadOnly(populateMissingResolver: true);
        return inner;
    }

    private sealed class InterfaceResourceConverter : JsonConverter<IHalResource>
    {
        public override IHalResource? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new NotSupportedException("Deserializing a hypermedia resource requires a concrete resource type.");

        public override void Write(Utf8JsonWriter writer, IHalResource value, JsonSerializerOptions options) =>
            JsonSerializer.Serialize(writer, value, value.GetType(), options);
    }

    private sealed class TypedResourceConverter<TResource> : JsonConverter<TResource>
        where TResource : IHalResource
    {
        private readonly bool _includeTemplates;
        private readonly JsonSerializerOptions _innerOptions;
        private readonly PropertyEntry[] _properties;

        public TypedResourceConverter(bool includeTemplates, JsonSerializerOptions options)
        {
            _includeTemplates = includeTemplates;
            _innerOptions = CreateInnerOptions(options);
            var typeInfo = _innerOptions.GetTypeInfo(typeof(TResource));
            _properties = BuildProperties(typeInfo, options);
        }

        public override TResource? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            JsonSerializer.Deserialize<TResource>(ref reader, _innerOptions);

        public override void Write(Utf8JsonWriter writer, TResource value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            foreach (var property in _properties)
            {
                if (property.IsTemplates && !_includeTemplates)
                {
                    continue;
                }

                var propertyValue = property.Get(value);
                if (property.ShouldSkip(value, propertyValue))
                {
                    continue;
                }

                writer.WritePropertyName(property.EncodedName);
                if (propertyValue is null)
                {
                    writer.WriteNullValue();
                }
                else
                {
                    var serializationType = property.UseRuntimeType ? propertyValue.GetType() : property.PropertyType;
                    JsonSerializer.Serialize(writer, propertyValue, serializationType, options);
                }
            }

            writer.WriteEndObject();
        }

        private static PropertyEntry[] BuildProperties(JsonTypeInfo typeInfo, JsonSerializerOptions options)
        {
            var entries = new List<PropertyEntry>(typeInfo.Properties.Count);
            foreach (var property in typeInfo.Properties)
            {
                if (property.Get is null)
                {
                    continue;
                }

                var ignoreCondition = ResolveIgnoreCondition(property, options.DefaultIgnoreCondition);
                var defaultValue = ignoreCondition == JsonIgnoreCondition.WhenWritingDefault && property.PropertyType.IsValueType
                    ? Activator.CreateInstance(property.PropertyType)
                    : null;
                var isEmbedded = string.Equals(property.Name, "_embedded", StringComparison.Ordinal);
                var isTemplates = string.Equals(property.Name, "_templates", StringComparison.Ordinal);
                var useRuntimeType = property.PropertyType == typeof(object) || property.PropertyType == typeof(IHalResource);

                entries.Add(new PropertyEntry(
                    JsonEncodedText.Encode(property.Name, options.Encoder),
                    property.Get,
                    property.PropertyType,
                    property.ShouldSerialize,
                    ignoreCondition,
                    defaultValue,
                    isEmbedded,
                    isTemplates,
                    useRuntimeType));
            }

            return [.. entries];
        }

        private static JsonIgnoreCondition ResolveIgnoreCondition(JsonPropertyInfo property, JsonIgnoreCondition fallback)
        {
            var attributes = property.AttributeProvider?.GetCustomAttributes(typeof(JsonIgnoreAttribute), inherit: true);
            if (attributes is { Length: > 0 } && attributes[0] is JsonIgnoreAttribute ignoreAttribute)
            {
                return ignoreAttribute.Condition;
            }

            return fallback;
        }
    }

    private readonly record struct PropertyEntry(
        JsonEncodedText EncodedName,
        Func<object, object?> Get,
        Type PropertyType,
        Func<object, object?, bool>? ShouldSerialize,
        JsonIgnoreCondition IgnoreCondition,
        object? DefaultValue,
        bool IsEmbedded,
        bool IsTemplates,
        bool UseRuntimeType)
    {
        public bool ShouldSkip(object parent, object? value)
        {
            if (value is null && (IsEmbedded || IsTemplates || IgnoreCondition is JsonIgnoreCondition.WhenWritingNull or JsonIgnoreCondition.WhenWritingDefault))
            {
                return true;
            }

            if (IgnoreCondition == JsonIgnoreCondition.WhenWritingDefault && Equals(value, DefaultValue))
            {
                return true;
            }

            return ShouldSerialize is not null && !ShouldSerialize(parent, value);
        }
    }
}
