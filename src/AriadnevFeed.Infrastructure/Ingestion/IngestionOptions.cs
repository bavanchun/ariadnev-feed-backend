namespace AriadnevFeed.Infrastructure.Ingestion;

public sealed class IngestionOptions
{
    public const string SectionName = "Ingestion";
    public const long DefaultMaxResponseBytes = 2L * 1024 * 1024;

    public IList<ConfiguredFeedSourceOptions> Sources { get; } = [];
    public TimeSpan PollTick { get; set; } = TimeSpan.FromSeconds(30);
    public int BatchSize { get; set; } = 4;
    public bool AllowPrivateAddresses { get; set; }
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(5);
    public TimeSpan FetchTimeout { get; set; } = TimeSpan.FromSeconds(20);
    public int MaxRedirects { get; set; } = 3;
    public long MaxResponseBytes { get; set; } = DefaultMaxResponseBytes;
}
