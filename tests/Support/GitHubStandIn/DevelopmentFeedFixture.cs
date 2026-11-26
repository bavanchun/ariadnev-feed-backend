using System.Security.Cryptography;
using System.Text;

namespace AriadnevFeed.Tests.GitHubStandIn;

public static class DevelopmentFeedFixture
{
    public const int ExpectedEntryCount = 30;
    private const string ResourceName = "AriadnevFeed.Tests.GitHubStandIn.Fixtures.development-feed.xml";

    private static readonly Lazy<(string Xml, string ETag)> Loaded = new(LoadFixture);

    public static string Xml => Loaded.Value.Xml;

    public static string ETag => Loaded.Value.ETag;

    private static (string Xml, string ETag) LoadFixture()
    {
        var assembly = typeof(DevelopmentFeedFixture).Assembly;
        using var stream = assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded fixture resource '{ResourceName}' was not found.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var xml = reader.ReadToEnd();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(xml));
        var etag = string.Concat("\"", Convert.ToHexStringLower(hash), "\"");
        return (xml, etag);
    }
}
