using AriadnevFeed.Api.Hypermedia;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using OpenIddict.Abstractions;
using OpenIddict.Server.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace AriadnevFeed.Api.Identity;

internal static partial class EndSessionEndpoint
{
    public static async Task<IResult> HandleAsync(
        HttpContext context,
        ILoggerFactory loggerFactory)
    {
        var logger = loggerFactory.CreateLogger("AriadnevFeed.Api.Identity.EndSessionEndpoint");
        var request = context.GetOpenIddictServerRequest();
        if (request is null || string.IsNullOrWhiteSpace(request.IdTokenHint))
        {
            LogMissingIdTokenHint(logger);
            return Problems.BadRequest("Invalid end-session request", "A valid id_token_hint is required.");
        }

        var authResult = await context.AuthenticateAsync(OpenIddictServerAspNetCoreDefaults.AuthenticationScheme)
            .ConfigureAwait(false);
        var subject = authResult.Succeeded ? authResult.Principal?.GetClaim(Claims.Subject) : null;
        if (!authResult.Succeeded || !Guid.TryParse(subject, out var userId))
        {
            LogInvalidIdTokenHint(logger);
            return Problems.BadRequest("Invalid end-session request", "The supplied id_token_hint is not valid.");
        }

        var cookieResult = await context.AuthenticateAsync(IdentityOptions.SignInCookieScheme)
            .ConfigureAwait(false);
        var cookieSubject = cookieResult.Succeeded ? cookieResult.Principal?.GetClaim(Claims.Subject) : null;
        if (Guid.TryParse(cookieSubject, out var cookieUserId) && cookieUserId == userId)
        {
            await context.SignOutAsync(IdentityOptions.SignInCookieScheme).ConfigureAwait(false);
            LogEndSessionSucceeded(logger, userId);
        }
        else
        {
            LogEndSessionCookiePreserved(logger, userId);
        }

        var properties = new AuthenticationProperties
        {
            RedirectUri = "/",
        };
        return Results.SignOut(properties, [OpenIddictServerAspNetCoreDefaults.AuthenticationScheme]);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Ended local sign-in session for user {UserId}")]
    private static partial void LogEndSessionSucceeded(ILogger logger, Guid userId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Preserved local sign-in cookie on end-session request for user {UserId} because cookie subject did not match")]
    private static partial void LogEndSessionCookiePreserved(ILogger logger, Guid userId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Rejected end-session request without id_token_hint")]
    private static partial void LogMissingIdTokenHint(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Rejected end-session request with an unverified id_token_hint")]
    private static partial void LogInvalidIdTokenHint(ILogger logger);
}
