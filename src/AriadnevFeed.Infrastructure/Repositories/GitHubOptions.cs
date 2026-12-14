namespace AriadnevFeed.Infrastructure.Repositories;

public sealed class GitHubOptions
{
    public const string PublicApiBaseUrl = "https://api.github.com/";
    public const int DefaultPointReserve = 500;
    public const long DefaultMaxResponseBytes = 5L * 1024 * 1024;

    public string ApiBaseUrl { get; set; } = PublicApiBaseUrl;

    /// <summary>A read-only token for public repositories. A secret: never logged, traced or stored.</summary>
    public string Token { get; set; } = string.Empty;

    /// <summary>GraphQL points left unused in each hourly window.</summary>
    public int PointReserve { get; set; } = DefaultPointReserve;

    public bool AllowPrivateAddresses { get; set; }

    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(5);

    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(30);

    public long MaxResponseBytes { get; set; } = DefaultMaxResponseBytes;
}
