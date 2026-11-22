using System.Text.Json;
using System.Text.Json.Serialization;

namespace AriadnevFeed.Api.Hypermedia;

public sealed record TemplateProperty(string Name, bool Required);
