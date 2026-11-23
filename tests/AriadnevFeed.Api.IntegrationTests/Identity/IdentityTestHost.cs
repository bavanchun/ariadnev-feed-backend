using AriadnevFeed.Tests.GitHubStandIn;
using AriadnevFeed.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AriadnevFeed.Api.IntegrationTests.Identity;

internal sealed class IdentityTestHost(
    WebApplicationFactory<ApiHost> factory,
    GitHubStandInServer standIn,
    string webClientSecret,
    string gitHubClientId,
    string gitHubClientSecret,
    CapturingLoggerProvider logCapture) : IAsyncDisposable
{
    public const string Issuer = "http://localhost:18081/v1/";
    public const string WebClientId = "ariadnev-feed-web";
    public const string RedirectUri = "http://localhost:3000/auth/callback";
    public const string PostLogoutRedirectUri = "http://localhost:3000/";

    public WebApplicationFactory<ApiHost> Factory { get; } = factory;

    public GitHubStandInServer StandIn { get; } = standIn;

    public string WebClientSecret { get; } = webClientSecret;

    public string GitHubClientId { get; } = gitHubClientId;

    public string GitHubClientSecret { get; } = gitHubClientSecret;

    public CapturingLoggerProvider LogCapture { get; } = logCapture;

    public HttpClient CreateApiClient() =>
        Factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("http://localhost:18081/"),
            AllowAutoRedirect = false,
            HandleCookies = false,
        });

    public static async Task<IdentityTestHost> CreateAsync(
        PlatformContainers platform,
        IReadOnlyDictionary<string, string?>? extraSettings = null,
        Action<IApplicationBuilder>? configureTestMiddleware = null,
        CancellationToken cancellationToken = default)
    {
        var webSecret = "test-web-" + Guid.NewGuid().ToString("N");
        var gitHubClientId = "test-gh-id-" + Guid.NewGuid().ToString("N");
        var gitHubClientSecret = "test-gh-sec-" + Guid.NewGuid().ToString("N");

        var standIn = await GitHubStandInServer.StartAsync(gitHubClientId, gitHubClientSecret, cancellationToken)
            .ConfigureAwait(false);

        var settings = new Dictionary<string, string?>(platform.ConnectionSettings, StringComparer.Ordinal)
        {
            ["Identity:Issuer"] = Issuer,
            ["Identity:UseEphemeralKeys"] = "true",
            ["Identity:Clients:Web:ClientId"] = WebClientId,
            ["Identity:Clients:Web:ClientSecret"] = webSecret,
            ["Identity:Clients:Web:RedirectUris:0"] = RedirectUri,
            ["Identity:Clients:Web:PostLogoutRedirectUris:0"] = PostLogoutRedirectUri,
            ["Identity:GitHub:ClientId"] = gitHubClientId,
            ["Identity:GitHub:ClientSecret"] = gitHubClientSecret,
            ["Identity:GitHub:AuthorizationEndpoint"] = standIn.AuthorizationEndpoint.AbsoluteUri,
            ["Identity:GitHub:TokenEndpoint"] = standIn.TokenEndpoint.AbsoluteUri,
            ["Identity:GitHub:UserInformationEndpoint"] = standIn.UserInformationEndpoint.AbsoluteUri,
        };

        if (extraSettings is not null)
        {
            foreach (var entry in extraSettings)
            {
                settings[entry.Key] = entry.Value;
            }
        }

        var logCapture = new CapturingLoggerProvider();
        var factory = new WebApplicationFactory<ApiHost>().WithWebHostBuilder(host =>
        {
            host.UseEnvironment("Development");
            host.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
            host.ConfigureLogging(logging => logging.AddProvider(logCapture));
            if (configureTestMiddleware is not null)
            {
                host.ConfigureServices(services =>
                    services.AddSingleton<IStartupFilter>(new TestMiddlewareStartupFilter(configureTestMiddleware)));
            }
        });

        return new IdentityTestHost(factory, standIn, webSecret, gitHubClientId, gitHubClientSecret, logCapture);
    }

    public async ValueTask DisposeAsync()
    {
        await Factory.DisposeAsync().ConfigureAwait(false);
        await StandIn.DisposeAsync().ConfigureAwait(false);
        LogCapture.Dispose();
    }

    private sealed class TestMiddlewareStartupFilter(Action<IApplicationBuilder> configure) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) =>
            app =>
            {
                next(app);
                configure(app);
            };
    }
}
