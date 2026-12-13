using System.Globalization;
using System.Security.Claims;
using AriadnevFeed.Api.Hypermedia;
using AriadnevFeed.Application;
using AriadnevFeed.Application.Identity;
using Microsoft.AspNetCore.Authentication;
using OpenIddict.Abstractions;
using OpenIddict.Client.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace AriadnevFeed.Api.Identity;

internal static partial class GitHubCallbackEndpoint
{
    public static async Task<IResult> HandleAsync(
        HttpContext context,
        Dispatcher dispatcher,
        TimeProvider clock,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger("AriadnevFeed.Api.Identity.GitHubCallbackEndpoint");
        var result = await context.AuthenticateAsync(OpenIddictClientAspNetCoreDefaults.AuthenticationScheme)
            .ConfigureAwait(false);
        if (!result.Succeeded || result.Principal is null)
        {
            LogGitHubAuthenticationFailed(logger);
            return Problems.BadRequest("External sign-in failed", "The GitHub sign-in response could not be verified.");
        }

        var returnUrl = result.Properties?.RedirectUri;
        if (!AuthorizationEndpoints.IsValidAuthorizeReturnUrl(returnUrl))
        {
            LogInvalidReturnUrl(logger);
            return Problems.BadRequest("Invalid return URL", "The return URL must target the authorization endpoint.");
        }

        if (!TryExtractGitHubProfile(result.Principal, out var gitHubId, out var login, out var name, out var avatarUrl))
        {
            LogMissingGitHubClaims(logger);
            return Problems.BadRequest("Incomplete external profile", "The GitHub profile did not include required claims.");
        }

        var now = clock.GetUtcNow();
        try
        {
            await dispatcher.SendAsync(
                new LinkGitHubAccount(gitHubId, login, name, avatarUrl, now),
                cancellationToken).ConfigureAwait(false);
        }
        catch (ArgumentException)
        {
            LogInvalidGitHubProfile(logger);
            return Problems.BadRequest("Invalid external profile", "The GitHub profile failed validation.");
        }

        var user = await dispatcher.QueryAsync<GetUserByGitHubId, UserSummary?>(
            new GetUserByGitHubId(gitHubId),
            cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            return TypedResults.Problem(
                title: "Unable to load linked account",
                statusCode: StatusCodes.Status500InternalServerError,
                type: Problems.DefaultType);
        }

#if DEBUG
        var developmentAdminGrant = context.RequestServices.GetService<DevelopmentAdminGrant>();
        if (developmentAdminGrant is not null)
        {
            await developmentAdminGrant.ApplyAsync(gitHubId, user.Id, cancellationToken).ConfigureAwait(false);
        }
#endif

        await SignInCookieAsync(context, user.Id).ConfigureAwait(false);
        LogGitHubSignInSucceeded(logger, user.Id);
        return Results.LocalRedirect(returnUrl!);
    }

    internal static bool TryExtractGitHubProfile(
        ClaimsPrincipal principal,
        out long gitHubId,
        out string login,
        out string? name,
        out string? avatarUrl)
    {
        var rawId = principal.GetClaim("id") ?? principal.GetClaim(ClaimTypes.NameIdentifier);
        var parsedLogin = principal.GetClaim("login");
        var parsedName = principal.GetClaim("name");
        var parsedAvatar = principal.GetClaim("avatar_url");

        if (!long.TryParse(rawId, NumberStyles.None, CultureInfo.InvariantCulture, out gitHubId) ||
            gitHubId <= 0 ||
            string.IsNullOrWhiteSpace(parsedLogin))
        {
            gitHubId = 0;
            login = string.Empty;
            name = null;
            avatarUrl = null;
            return false;
        }

        login = parsedLogin;
        name = parsedName;
        avatarUrl = parsedAvatar;
        return true;
    }

    private static Task SignInCookieAsync(HttpContext context, Guid userId)
    {
        var identity = new ClaimsIdentity(
            authenticationType: IdentityOptions.SignInCookieScheme,
            nameType: Claims.Name,
            roleType: Claims.Role);
        identity.AddClaim(new Claim(Claims.Subject, userId.ToString("D")));

        var properties = new AuthenticationProperties
        {
            IsPersistent = false,
        };
        return context.SignInAsync(
            IdentityOptions.SignInCookieScheme,
            new ClaimsPrincipal(identity),
            properties);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Completed GitHub sign-in for user {UserId}")]
    private static partial void LogGitHubSignInSucceeded(ILogger logger, Guid userId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "GitHub callback authentication failed")]
    private static partial void LogGitHubAuthenticationFailed(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Rejected GitHub callback with an invalid return URL")]
    private static partial void LogInvalidReturnUrl(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Rejected GitHub callback with missing profile claims")]
    private static partial void LogMissingGitHubClaims(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Rejected GitHub callback with profile values outside limits")]
    private static partial void LogInvalidGitHubProfile(ILogger logger);
}
