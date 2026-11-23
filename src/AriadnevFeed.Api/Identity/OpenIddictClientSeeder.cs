using Microsoft.Extensions.Options;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace AriadnevFeed.Api.Identity;

internal sealed partial class OpenIddictClientSeeder(
    IServiceScopeFactory scopes,
    IOptions<IdentityOptions> identityOptions,
    IConfiguration configuration,
    IHostEnvironment environment,
    ILogger<OpenIddictClientSeeder> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var webClient = identityOptions.Value.Clients.Web;
        if (string.IsNullOrWhiteSpace(webClient.ClientSecret))
        {
            if (!environment.IsDevelopment())
            {
                throw new InvalidOperationException(
                    "Missing required setting Identity:Clients:Web:ClientSecret (environment variable Identity__Clients__Web__ClientSecret).");
            }

            LogWebClientSecretMissingInDevelopment(logger);
            return;
        }

        if (string.IsNullOrWhiteSpace(configuration.GetConnectionString("platform")))
        {
            if (!environment.IsDevelopment())
            {
                throw new InvalidOperationException("Missing connection configuration for platform.");
            }

            LogConnectionMissingInDevelopment(logger);
            return;
        }

        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            await SeedApiScopeAsync(scope.ServiceProvider, cancellationToken).ConfigureAwait(false);
            await SeedWebClientAsync(scope.ServiceProvider, webClient, cancellationToken).ConfigureAwait(false);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private static async Task SeedApiScopeAsync(IServiceProvider provider, CancellationToken cancellationToken)
    {
        var manager = provider.GetRequiredService<IOpenIddictScopeManager>();
        var descriptor = new OpenIddictScopeDescriptor
        {
            Name = IdentityOptions.DefaultApiScope,
            DisplayName = "AriadnevFeed API access",
            Resources = { IdentityOptions.DefaultApiAudience },
        };

        var existing = await manager.FindByNameAsync(IdentityOptions.DefaultApiScope, cancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            await manager.CreateAsync(descriptor, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await manager.UpdateAsync(existing, descriptor, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task SeedWebClientAsync(
        IServiceProvider provider,
        IdentityOptions.WebClientOptions webClient,
        CancellationToken cancellationToken)
    {
        var manager = provider.GetRequiredService<IOpenIddictApplicationManager>();
        var descriptor = BuildWebClientDescriptor(webClient);

        var existing = await manager.FindByClientIdAsync(webClient.ClientId, cancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            await manager.CreateAsync(descriptor, cancellationToken).ConfigureAwait(false);
            LogWebClientSeeded(logger, webClient.ClientId, "created");
        }
        else
        {
            await manager.UpdateAsync(existing, descriptor, cancellationToken).ConfigureAwait(false);
            LogWebClientSeeded(logger, webClient.ClientId, "updated");
        }
    }

    private static OpenIddictApplicationDescriptor BuildWebClientDescriptor(IdentityOptions.WebClientOptions webClient)
    {
        var descriptor = new OpenIddictApplicationDescriptor
        {
            ClientId = webClient.ClientId,
            ClientSecret = webClient.ClientSecret,
            ClientType = ClientTypes.Confidential,
            ConsentType = ConsentTypes.Implicit,
            DisplayName = "AriadnevFeed Web BFF",
            Permissions =
            {
                Permissions.Endpoints.Authorization,
                Permissions.Endpoints.Token,
                Permissions.Endpoints.Revocation,
                Permissions.Endpoints.EndSession,
                Permissions.GrantTypes.AuthorizationCode,
                Permissions.GrantTypes.RefreshToken,
                Permissions.ResponseTypes.Code,
                Permissions.Scopes.Profile,
                Permissions.Prefixes.Scope + IdentityOptions.DefaultApiScope,
            },
            Requirements =
            {
                Requirements.Features.ProofKeyForCodeExchange,
            },
        };

        AddAbsoluteUris(
            webClient.RedirectUris,
            descriptor.RedirectUris,
            "Identity:Clients:Web:RedirectUris");
        AddAbsoluteUris(
            webClient.PostLogoutRedirectUris,
            descriptor.PostLogoutRedirectUris,
            "Identity:Clients:Web:PostLogoutRedirectUris");

        return descriptor;
    }

    private static void AddAbsoluteUris(
        IList<string> rawUris,
        HashSet<Uri> target,
        string settingName)
    {
        foreach (var rawUri in rawUris)
        {
            if (string.IsNullOrWhiteSpace(rawUri) ||
                !Uri.TryCreate(rawUri.Trim(), UriKind.Absolute, out var uri) ||
                (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) ||
                string.IsNullOrWhiteSpace(uri.Host))
            {
                throw new InvalidOperationException(
                    $"Setting {settingName} contains an invalid or non-absolute HTTP/HTTPS URI.");
            }

            target.Add(uri);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "OpenIddict client {ClientId} {Action}")]
    private static partial void LogWebClientSeeded(ILogger logger, string clientId, string action);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Skipping OpenIddict web client seeding in Development because Identity:Clients:Web:ClientSecret is not configured")]
    private static partial void LogWebClientSecretMissingInDevelopment(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Skipping OpenIddict web client seeding in Development because ConnectionStrings:platform is not configured")]
    private static partial void LogConnectionMissingInDevelopment(ILogger logger);
}
