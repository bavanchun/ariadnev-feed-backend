using System.Text.Json.Serialization;

namespace AriadnevFeed.Tests.GitHubStandIn;

public sealed record GitHubStandInUser(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("login")] string Login,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("avatar_url")] string? AvatarUrl)
{
    public static GitHubStandInUser DefaultDevelopmentMember { get; } = new(
        Id: 900001,
        Login: "ariadnev-dev",
        Name: "Development member",
        AvatarUrl: null);

    /// <summary>The account the AppHost's development admin option lists for the admin role.</summary>
    public static GitHubStandInUser DefaultDevelopmentAdmin { get; } = new(
        Id: 900002,
        Login: "ariadnev-dev-admin",
        Name: "Development admin",
        AvatarUrl: null);
}
