using System.Text.Json;
using System.Text.Json.Serialization;

namespace AriadnevFeed.Api.Hypermedia;

public sealed record Template(string Method, string Target, IReadOnlyList<TemplateProperty> Properties);
