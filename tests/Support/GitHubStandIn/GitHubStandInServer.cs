using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace AriadnevFeed.Tests.GitHubStandIn;

public sealed class GitHubStandInServer : IAsyncDisposable
{
    private readonly WebApplication _app;

    private GitHubStandInServer(WebApplication app, GitHubStandInState state, Uri baseUri)
    {
        _app = app;
        State = state;
        BaseUri = baseUri;
    }

    public GitHubStandInState State { get; }

    public Uri BaseUri { get; }

    public Uri AuthorizationEndpoint => new(BaseUri, "/login/oauth/authorize");

    public Uri TokenEndpoint => new(BaseUri, "/login/oauth/access_token");

    public Uri UserInformationEndpoint => new(BaseUri, "/user");

    public Uri DevelopmentFeedEndpoint => new(BaseUri, "/feeds/development.xml");

    public static async Task<GitHubStandInServer> StartAsync(
        string? expectedClientId = null,
        string? expectedClientSecret = null,
        CancellationToken cancellationToken = default)
    {
        var state = new GitHubStandInState
        {
            ExpectedClientId = expectedClientId,
            ExpectedClientSecret = expectedClientSecret,
        };

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();

        var app = builder.Build();
        app.MapGitHubStandIn(state);
        await app.StartAsync(cancellationToken).ConfigureAwait(false);

        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses;
        var address = addresses?.FirstOrDefault()
            ?? throw new InvalidOperationException("GitHub stand-in server did not expose a listening address.");

        return new GitHubStandInServer(app, state, new Uri(address, UriKind.Absolute));
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync(CancellationToken.None).ConfigureAwait(false);
        await _app.DisposeAsync().ConfigureAwait(false);
    }
}
