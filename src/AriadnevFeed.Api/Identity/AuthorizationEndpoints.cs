using System.Security.Claims;
using AriadnevFeed.Api.Hypermedia;
using AriadnevFeed.Application;
using AriadnevFeed.Application.Identity;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Abstractions;
using OpenIddict.Client.AspNetCore;
using OpenIddict.Server.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace AriadnevFeed.Api.Identity;

internal static partial class AuthorizationEndpoints
{
    public const string AuthorizePath = "/v1/connect/authorize";
    public const string GitHubCallbackPath = "/v1/connect/github/callback";
    public const string EndSessionPath = "/v1/connect/endsession";

    public static WebApplication MapIdentityEndpoints(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (IdentityServiceExtensions.IsOpenApiDocumentGeneration())
        {
            return app;
        }

        app.MapMethods(AuthorizePath, [HttpMethods.Get, HttpMethods.Post], AuthorizeAsync)
            .ExcludeFromDescription();
        app.MapMethods(GitHubCallbackPath, [HttpMethods.Get, HttpMethods.Post], GitHubCallbackEndpoint.HandleAsync)
            .ExcludeFromDescription();
        app.MapMethods(EndSessionPath, [HttpMethods.Get, HttpMethods.Post], EndSessionEndpoint.HandleAsync)
            .ExcludeFromDescription();

        return app;
    }

    public static bool IsValidAuthorizeReturnUrl(string? returnUrl)
    {
        if (string.IsNullOrWhiteSpace(returnUrl))
        {
            return false;
        }

        if (!returnUrl.StartsWith(AuthorizePath + "?", StringComparison.Ordinal) ||
            returnUrl.Length <= AuthorizePath.Length + 1)
        {
            return false;
        }

        if (returnUrl.Contains('\\', StringComparison.Ordinal) ||
            returnUrl.Contains('#', StringComparison.Ordinal) ||
            returnUrl.Any(char.IsControl))
        {
            return false;
        }

        return Uri.TryCreate(returnUrl, UriKind.Relative, out _);
    }

    private static async Task<IResult> AuthorizeAsync(
        HttpContext context,
        Dispatcher dispatcher,
        IOpenIddictScopeManager scopeManager,
        IOptions<IdentityOptions> identityOptions,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger("AriadnevFeed.Api.Identity.AuthorizationEndpoints");
        var request = context.GetOpenIddictServerRequest()
            ?? throw new InvalidOperationException("The OpenID Connect authorization request cannot be retrieved.");

        var cookieResult = await context.AuthenticateAsync(IdentityOptions.SignInCookieScheme)
            .ConfigureAwait(false);
        var promptLogin = request.HasPromptValue(PromptValues.Login);

        if (!cookieResult.Succeeded || promptLogin)
        {
            return ChallengeGitHub(context, identityOptions.Value, request);
        }

        var subject = cookieResult.Principal?.GetClaim(Claims.Subject);
        if (!Guid.TryParse(subject, out var userId))
        {
            await context.SignOutAsync(IdentityOptions.SignInCookieScheme).ConfigureAwait(false);
            return ChallengeGitHub(context, identityOptions.Value, request);
        }

        var user = await dispatcher.QueryAsync<GetCurrentUser, CurrentUserView?>(
            new GetCurrentUser(userId),
            cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            await context.SignOutAsync(IdentityOptions.SignInCookieScheme).ConfigureAwait(false);
            return ChallengeGitHub(context, identityOptions.Value, request);
        }

        var principal = await BuildPrincipalAsync(user, request, scopeManager, cancellationToken).ConfigureAwait(false);
        LogAuthorizationGranted(logger, user.Id);
        return Results.SignIn(principal, authenticationScheme: OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
    }

    private static IResult ChallengeGitHub(
        HttpContext context,
        IdentityOptions identityOptions,
        OpenIddictRequest request)
    {
        if (!identityOptions.GitHub.HasCredentials)
        {
            return TypedResults.Problem(
                title: "GitHub sign-in is not configured",
                statusCode: StatusCodes.Status503ServiceUnavailable,
                type: Problems.DefaultType);
        }

        var query = BuildReturnQuery(context, request);
        var returnUrl = AuthorizePath + query;
        if (!IsValidAuthorizeReturnUrl(returnUrl))
        {
            return Problems.BadRequest("Invalid authorization request", "Unable to build a safe return URL.");
        }

        var properties = new AuthenticationProperties
        {
            RedirectUri = returnUrl,
            Items =
            {
                [OpenIddictClientAspNetCoreConstants.Properties.ProviderName] = IdentityOptions.GitHubProviderName,
            },
        };
        return Results.Challenge(properties, [OpenIddictClientAspNetCoreDefaults.AuthenticationScheme]);
    }

    private static string BuildReturnQuery(HttpContext context, OpenIddictRequest request)
    {
        var pairs = new List<KeyValuePair<string, string?>>();
        var parameters = context.Request.HasFormContentType
            ? request.GetParameters().Select(static p => new KeyValuePair<string, string?>(p.Key, p.Value.ToString()))
            : context.Request.Query.SelectMany(static p => p.Value.Select(v => new KeyValuePair<string, string?>(p.Key, v)));

        foreach (var pair in parameters)
        {
            if (string.Equals(pair.Key, Parameters.Prompt, StringComparison.Ordinal))
            {
                var remaining = (pair.Value ?? string.Empty)
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(static value => !string.Equals(value, PromptValues.Login, StringComparison.Ordinal))
                    .ToArray();
                if (remaining.Length > 0)
                {
                    pairs.Add(new KeyValuePair<string, string?>(pair.Key, string.Join(' ', remaining)));
                }

                continue;
            }

            pairs.Add(pair);
        }

        return QueryString.Create(pairs).ToUriComponent();
    }

    private static async Task<ClaimsPrincipal> BuildPrincipalAsync(
        CurrentUserView user,
        OpenIddictRequest request,
        IOpenIddictScopeManager scopeManager,
        CancellationToken cancellationToken)
    {
        var identity = new ClaimsIdentity(
            authenticationType: TokenValidationParameters.DefaultAuthenticationType,
            nameType: Claims.Name,
            roleType: Claims.Role);

        var scopes = request.GetScopes();
        identity.SetClaim(Claims.Subject, user.Id.ToString("D"));
        if (scopes.Contains(Scopes.Profile, StringComparer.Ordinal))
        {
            identity.SetClaim(Claims.Name, user.DisplayName);
            identity.SetClaim(Claims.PreferredUsername, user.GitHubLogin);
            if (!string.IsNullOrWhiteSpace(user.AvatarUrl))
            {
                identity.SetClaim(Claims.Picture, user.AvatarUrl);
            }
        }

        identity.SetScopes(scopes);
        var resources = new List<string>();
        await foreach (var resource in scopeManager.ListResourcesAsync(scopes, cancellationToken).ConfigureAwait(false))
        {
            resources.Add(resource);
        }

        identity.SetResources(resources);
        identity.SetDestinations(GetDestinations);
        return new ClaimsPrincipal(identity);
    }

    private static IEnumerable<string> GetDestinations(Claim claim)
    {
        switch (claim.Type)
        {
            case Claims.Subject:
                yield return Destinations.AccessToken;
                yield return Destinations.IdentityToken;
                yield break;
            case Claims.Name:
            case Claims.PreferredUsername:
            case Claims.Picture:
                if (claim.Subject?.HasScope(Scopes.Profile) == true)
                {
                    yield return Destinations.IdentityToken;
                }

                yield break;
            default:
                yield break;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Authorization granted for user {UserId}")]
    private static partial void LogAuthorizationGranted(ILogger logger, Guid userId);
}
