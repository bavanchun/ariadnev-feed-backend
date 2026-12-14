using System.Text.Json.Serialization;
using AriadnevFeed.Api.Hypermedia;

namespace AriadnevFeed.Api.Identity;

public sealed record CurrentUser(
    [property: JsonRequired] Guid Id,
    [property: JsonRequired] string DisplayName,
    [property: JsonPropertyName("githubLogin"), JsonRequired] string GithubLogin,
    string? AvatarUrl,
    [property: JsonRequired] IReadOnlyList<string> Roles,
    [property: JsonPropertyName("_links"), JsonRequired] CurrentUserLinks Links) : IHalResource
{
    object IHalResource.Links => Links;
}
