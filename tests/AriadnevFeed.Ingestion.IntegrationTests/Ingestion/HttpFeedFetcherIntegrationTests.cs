using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using AriadnevFeed.Application.Ingestion;
using AriadnevFeed.Domain.Ingestion;
using AriadnevFeed.Domain.Platform;
using AriadnevFeed.Infrastructure.Ingestion;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace AriadnevFeed.Ingestion.IntegrationTests.Ingestion;

public sealed class HttpFeedFetcherIntegrationTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.0.0.1", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("255.255.255.255", false)]
    [InlineData("::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("fc00::1", false)]
    [InlineData("fd12:3456:789a::1", false)]
    [InlineData("::ffff:127.0.0.1", false)]
    [InlineData("::ffff:10.0.0.5", false)]
    [InlineData("::ffff:169.254.169.254", false)]
    [InlineData("64:ff9b::127.0.0.1", false)]
    [InlineData("93.184.216.34", true)]
    [InlineData("2606:2800:220:1:248:1893:25c8:1946", true)]
    public void AddressGuardClassifiesPublicAndNonPublicAddresses(string ip, bool expectedPublic)
    {
        Assert.Equal(expectedPublic, AddressGuard.IsPublicAddress(IPAddress.Parse(ip)));
    }

    [Fact]
    public void AddressGuardInterleavesAddressFamiliesForHappyEyeballs()
    {
        var v6First = IPAddress.Parse("2001:4860:4802:32::1b");
        var v6Second = IPAddress.Parse("2001:4860:4802:34::1b");
        var v4First = IPAddress.Parse("216.239.32.27");
        var v4Second = IPAddress.Parse("216.239.34.27");

        var ordered = AddressGuard.OrderForHappyEyeballs([v6First, v6Second, v4First, v4Second]);

        Assert.Equal([v6First, v4First, v6Second, v4Second], ordered);
    }

    [Fact]
    public async Task AddressGuardFallsBackWhenFirstAddressStallsAndRejectsMixedPrivateResolutions()
    {
        var token = TestContext.Current.CancellationToken;
        var publicV6 = IPAddress.Parse("2001:4860:4802:32::1b");
        var publicV4 = IPAddress.Parse("216.239.32.27");
        var privateV4 = IPAddress.Parse("127.0.0.1");

        var mixedConnectCalls = 0;
        var blocked = await Assert.ThrowsAnyAsync<Exception>(async () =>
            await AddressGuard.ConnectToAddressesAsync(
                [publicV6, privateV4],
                443,
                allowPrivateAddresses: false,
                TimeSpan.FromMilliseconds(50),
                (_, _, _) =>
                {
                    Interlocked.Increment(ref mixedConnectCalls);
                    return ValueTask.FromResult<Stream>(new MemoryStream());
                },
                token).ConfigureAwait(false));
        Assert.Equal("BlockedFeedAddressException", blocked.GetType().Name);
        Assert.Equal(0, mixedConnectCalls);

        var stalledCanceled = false;
        using var winnerStream = new MemoryStream();
        await using var connected = await AddressGuard.ConnectToAddressesAsync(
            [publicV6, publicV4],
            443,
            allowPrivateAddresses: false,
            TimeSpan.FromMilliseconds(50),
            async (address, _, ct) =>
            {
                if (address.Equals(publicV6))
                {
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        stalledCanceled = true;
                        throw;
                    }
                }

                return winnerStream;
            },
            token);

        Assert.Same(winnerStream, connected);
        Assert.True(stalledCanceled);
    }

    [Fact]
    public async Task FetchesRssWithHeadersAndHandlesConditionalNotModified()
    {
        var token = TestContext.Current.CancellationToken;
        string? observedUserAgent = null;
        string? observedAccept = null;
        string? observedIfNoneMatch = null;
        string? observedIfModifiedSince = null;
        var lastModified = new DateTimeOffset(2026, 11, 23, 10, 0, 0, TimeSpan.Zero);

        await using var server = await StartFixtureServerAsync(app =>
        {
            app.MapGet("/rss.xml", async context =>
            {
                observedUserAgent = context.Request.Headers.UserAgent.ToString();
                observedAccept = context.Request.Headers.Accept.ToString();
                observedIfNoneMatch = context.Request.Headers.IfNoneMatch.ToString();
                observedIfModifiedSince = context.Request.Headers.IfModifiedSince.ToString();
                if (string.Equals(observedIfNoneMatch, "\"v1\"", StringComparison.Ordinal))
                {
                    context.Response.StatusCode = StatusCodes.Status304NotModified;
                    return;
                }

                context.Response.Headers.ETag = "\"v1\"";
                context.Response.Headers.LastModified = lastModified.ToString("R", CultureInfo.InvariantCulture);
                context.Response.ContentType = "application/rss+xml; charset=utf-8";
                await context.Response.WriteAsync(ReadFixture("sample-rss-v1.xml"), token).ConfigureAwait(false);
            });
        }, token);

        await using var provider = BuildIngestionProvider(allowPrivateAddresses: true);
        var fetcher = provider.GetRequiredService<IFeedFetcher>();
        var parser = provider.GetRequiredService<IFeedParser>();
        var rssSource = CreateSource(server.Url("/rss.xml"));

        await using (var first = await fetcher.FetchAsync(rssSource, token))
        {
            Assert.Equal(FeedFetchOutcome.Updated, first.Outcome);
            Assert.Equal("\"v1\"", first.ETag);
            Assert.Equal(lastModified, first.LastModified);
            Assert.StartsWith("AriadnevFeed/", observedUserAgent, StringComparison.Ordinal);
            Assert.Contains("(+https://feed.ariadnev.com)", observedUserAgent, StringComparison.Ordinal);
            Assert.Contains("application/rss+xml", observedAccept, StringComparison.Ordinal);

            var parsed = parser.Parse(first.Body!, rssSource, Now);
            Assert.Equal(2, parsed.Entries.Count);
            Assert.Equal(1, parsed.SkippedCount);
            Assert.Equal("Hello engineers. Plain text summary.", parsed.Entries[0].Excerpt);
            Assert.Equal("vi", parsed.Entries[1].Language);
        }

        rssSource.UpdateValidators("\"v1\"", lastModified);
        await using (var second = await fetcher.FetchAsync(rssSource, token))
        {
            Assert.Equal(FeedFetchOutcome.NotModified, second.Outcome);
            Assert.Equal("\"v1\"", observedIfNoneMatch);
            Assert.Equal(lastModified.ToString("R", CultureInfo.InvariantCulture), observedIfModifiedSince);
        }
    }

    [Fact]
    public async Task FetchesAndParsesAtomFeedWithLanguageOverride()
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = await StartFixtureServerAsync(app =>
        {
            app.MapGet("/atom.xml", async context =>
            {
                context.Response.ContentType = "application/atom+xml; charset=utf-8";
                await context.Response.WriteAsync(ReadFixture("sample-atom.xml"), token).ConfigureAwait(false);
            });
        }, token);

        await using var provider = BuildIngestionProvider(allowPrivateAddresses: true);
        var fetcher = provider.GetRequiredService<IFeedFetcher>();
        var parser = provider.GetRequiredService<IFeedParser>();
        var atomSource = CreateSource(server.Url("/atom.xml"), language: "vi");

        await using var atomFetch = await fetcher.FetchAsync(atomSource, token);
        Assert.Equal(FeedFetchOutcome.Updated, atomFetch.Outcome);

        var parsedAtom = parser.Parse(atomFetch.Body!, atomSource, Now);
        Assert.Equal(2, parsedAtom.Entries.Count);
        Assert.Equal("Atom Entry One", parsedAtom.Entries[0].Title);
        Assert.Equal("First paragraph. Second paragraph.", parsedAtom.Entries[0].Excerpt);
        Assert.Equal("en", parsedAtom.Entries[0].Language);
        Assert.Equal("vi", parsedAtom.Entries[1].Language);
    }

    [Fact]
    public async Task RejectsOversizedUncompressedAndCompressedBodies()
    {
        var token = TestContext.Current.CancellationToken;
        var threeMegabytes = new byte[3 * 1024 * 1024];
        Array.Fill(threeMegabytes, (byte)'A');
        byte[] compressedBomb;
        using (var compressed = new MemoryStream())
        {
            await using (var gzip = new GZipStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
            {
                await gzip.WriteAsync(threeMegabytes, token);
            }

            compressedBomb = compressed.ToArray();
        }

        Assert.True(compressedBomb.Length < 64 * 1024);

        await using var server = await StartFixtureServerAsync(app =>
        {
            app.MapGet("/large.xml", async context =>
            {
                context.Response.ContentLength = threeMegabytes.Length;
                await context.Response.Body.WriteAsync(threeMegabytes, token).ConfigureAwait(false);
            });
            app.MapGet("/gzip-bomb.xml", async context =>
            {
                context.Response.Headers.ContentEncoding = "gzip";
                context.Response.ContentLength = compressedBomb.Length;
                await context.Response.Body.WriteAsync(compressedBomb, token).ConfigureAwait(false);
            });
        }, token);

        await using var provider = BuildIngestionProvider(allowPrivateAddresses: true);
        var fetcher = provider.GetRequiredService<IFeedFetcher>();

        await using var large = await fetcher.FetchAsync(CreateSource(server.Url("/large.xml")), token);
        Assert.Equal(FeedFetchOutcome.Failed, large.Outcome);
        Assert.Equal(FetchFailureKind.TooLarge, large.FailureKind);

        await using var bomb = await fetcher.FetchAsync(CreateSource(server.Url("/gzip-bomb.xml")), token);
        Assert.Equal(FeedFetchOutcome.Failed, bomb.Outcome);
        Assert.Equal(FetchFailureKind.TooLarge, bomb.FailureKind);
    }

    [Fact]
    public async Task RefusesDirectLoopbackAndRedirectToLoopbackWhenGuardIsEnabled()
    {
        var token = TestContext.Current.CancellationToken;
        var directHits = 0;
        var redirectTargetHits = 0;

        await using var internalServer = await StartFixtureServerAsync(app =>
        {
            app.MapGet("/internal-target", async context =>
            {
                Interlocked.Increment(ref redirectTargetHits);
                await context.Response.WriteAsync(ReadFixture("sample-rss-v1.xml"), token).ConfigureAwait(false);
            });
        }, token);

        var internalTargetUrl = internalServer.Url("/internal-target");
        await using var originServer = await StartFixtureServerAsync(app =>
        {
            app.MapGet("/direct.xml", async context =>
            {
                Interlocked.Increment(ref directHits);
                await context.Response.WriteAsync(ReadFixture("sample-rss-v1.xml"), token).ConfigureAwait(false);
            });
            app.MapGet("/redirect-hop", context => { context.Response.Redirect(internalTargetUrl.AbsoluteUri); return Task.CompletedTask; });
            app.MapGet("/redirect-file", context =>
            {
                context.Response.StatusCode = StatusCodes.Status302Found;
                context.Response.Headers.Location = "file:///etc/passwd";
                return Task.CompletedTask;
            });
        }, token);

        await using var strictProvider = BuildIngestionProvider(allowPrivateAddresses: false);
        var strictFetcher = strictProvider.GetRequiredService<IFeedFetcher>();
        await using var directResult = await strictFetcher.FetchAsync(CreateSource(originServer.Url("/direct.xml")), token);
        Assert.Equal(FeedFetchOutcome.Failed, directResult.Outcome);
        Assert.Equal(FetchFailureKind.BlockedAddress, directResult.FailureKind);
        Assert.Equal(0, Volatile.Read(ref directHits));

        await using var redirectProvider = BuildRedirectGuardProvider(originServer.Url("/").Port);
        var redirectFetcher = redirectProvider.GetRequiredService<IFeedFetcher>();

        await using var redirectResult = await redirectFetcher.FetchAsync(CreateSource(originServer.Url("/redirect-hop")), token);
        Assert.Equal(FeedFetchOutcome.Failed, redirectResult.Outcome);
        Assert.Equal(FetchFailureKind.BlockedAddress, redirectResult.FailureKind);
        Assert.Equal(0, Volatile.Read(ref redirectTargetHits));

        await using var fileSchemeResult = await redirectFetcher.FetchAsync(CreateSource(originServer.Url("/redirect-file")), token);
        Assert.Equal(FeedFetchOutcome.Failed, fileSchemeResult.Outcome);
        Assert.Equal(FetchFailureKind.BlockedAddress, fileSchemeResult.FailureKind);
    }

    private static ServiceProvider BuildRedirectGuardProvider(int allowedOriginPort) =>
        BuildIngestionProvider(allowPrivateAddresses: false, services =>
        {
            services.AddHttpClient(nameof(IFeedFetcher))
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    ConnectCallback = (ctx, ct) =>
                        AddressGuard.ConnectAsync(ctx, allowPrivateAddresses: ctx.DnsEndPoint.Port == allowedOriginPort, ct),
                });
        });

    [Fact]
    public async Task RejectsDtdDocumentsAndMapsServerErrorsToHttpStatusFailure()
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = await StartFixtureServerAsync(app =>
        {
            app.MapGet("/dtd.xml", async context =>
            {
                context.Response.ContentType = "application/rss+xml";
                await context.Response.WriteAsync(ReadFixture("dtd-injection.xml"), token).ConfigureAwait(false);
            });
            app.MapGet("/error.xml", context =>
            {
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                return Task.CompletedTask;
            });
        }, token);

        await using var provider = BuildIngestionProvider(allowPrivateAddresses: true);
        var fetcher = provider.GetRequiredService<IFeedFetcher>();
        var parser = provider.GetRequiredService<IFeedParser>();

        var dtdSource = CreateSource(server.Url("/dtd.xml"));
        await using var dtdFetch = await fetcher.FetchAsync(dtdSource, token);
        Assert.Equal(FeedFetchOutcome.Updated, dtdFetch.Outcome);
        Assert.Throws<FeedParseException>(() => parser.Parse(dtdFetch.Body!, dtdSource, Now));

        await using var errorFetch = await fetcher.FetchAsync(CreateSource(server.Url("/error.xml")), token);
        Assert.Equal(FeedFetchOutcome.Failed, errorFetch.Outcome);
        Assert.Equal(FetchFailureKind.HttpStatus, errorFetch.FailureKind);
    }

    private static ServiceProvider BuildIngestionProvider(
        bool allowPrivateAddresses,
        Action<IServiceCollection>? configure = null)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["Ingestion:AllowPrivateAddresses"] = allowPrivateAddresses ? "true" : "false",
            })
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton<IHostEnvironment>(new DevelopmentHostEnvironment());
        services.AddLogging();
        services.AddIngestionModule(config);
        configure?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private static FeedSource CreateSource(Uri feedUrl, string language = "en") =>
        FeedSource.Create(
            MessageId.Create(Now),
            "fixture-feed",
            "Fixture Feed",
            feedUrl,
            new Uri("https://sample.example.com/"),
            language,
            TimeSpan.FromMinutes(30),
            Now);

    private static string ReadFixture(string fileName) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "rss", fileName), Encoding.UTF8);

    private static async Task<FixtureServer> StartFixtureServerAsync(
        Action<WebApplication> mapRoutes,
        CancellationToken cancellationToken)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        mapRoutes(app);
        await app.StartAsync(cancellationToken).ConfigureAwait(false);
        return new FixtureServer(app);
    }

    private sealed class FixtureServer(WebApplication app) : IAsyncDisposable
    {
        public Uri Url(string path) => new(new Uri(app.Urls.Single()), path);

        public async ValueTask DisposeAsync()
        {
            await app.StopAsync().ConfigureAwait(false);
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class DevelopmentHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "IngestionTests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
