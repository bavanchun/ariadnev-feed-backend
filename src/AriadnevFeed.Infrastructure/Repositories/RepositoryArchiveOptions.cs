namespace AriadnevFeed.Infrastructure.Repositories;

public sealed class RepositoryArchiveOptions
{
    public const string PublicBaseUrl = "https://data.gharchive.org/";
    public const long DefaultMaxFileBytes = 32L * 1024 * 1024;

    /// <summary>GH Archive can be switched off alone; search discovery and the sweep go on.</summary>
    public bool Enabled { get; set; }

    public string BaseUrl { get; set; } = PublicBaseUrl;

    public bool AllowPrivateAddresses { get; set; }

    /// <summary>
    /// The most compressed bytes read of one hourly file. Files measured in December 2026 were 4.7 to
    /// 6.5 MB.
    /// </summary>
    public long MaxFileBytes { get; set; } = DefaultMaxFileBytes;

    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan FileTimeout { get; set; } = TimeSpan.FromMinutes(10);
}
