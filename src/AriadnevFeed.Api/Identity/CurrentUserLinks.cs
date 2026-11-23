using System.Text.Json.Serialization;
using AriadnevFeed.Api.Hypermedia;

namespace AriadnevFeed.Api.Identity;

public sealed record CurrentUserLinks(
    [property: JsonRequired] Link Self);
