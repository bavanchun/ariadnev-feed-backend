using System.Text.Json.Serialization;

namespace AriadnevFeed.Api.Repositories;

public sealed record RepositoryEmbedded(
    [property: JsonRequired] IReadOnlyList<RepositorySummary> Related);
