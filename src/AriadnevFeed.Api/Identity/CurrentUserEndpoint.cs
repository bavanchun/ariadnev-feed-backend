using AriadnevFeed.Api.Hypermedia;
using AriadnevFeed.Application;
using AriadnevFeed.Application.Identity;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Net.Http.Headers;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace AriadnevFeed.Api.Identity;

internal static class CurrentUserEndpoint
{
    internal const string RouteName = "getCurrentUser";

    public static RouteGroupBuilder MapCurrentUserEndpoint(this RouteGroupBuilder group)
    {
        ArgumentNullException.ThrowIfNull(group);

        group.MapGet("/me", GetAsync)
            .WithName(RouteName)
            .WithSummary("Current authenticated user")
            .WithDescription("Returns the profile of the authenticated member associated with the bearer access token, with the names of the roles the account holds (empty for a member without a role).")
            .RequireAuthorization(IdentityOptions.ApiScopePolicy)
            .Produces<CurrentUser>(StatusCodes.Status200OK, HalNegotiation.HalForms, HalNegotiation.Hal)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status406NotAcceptable)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        return group;
    }

    private static async Task<IResult> GetAsync(
        HttpContext context,
        Dispatcher dispatcher,
        LinkGenerator links,
        CancellationToken cancellationToken)
    {
        HalNegotiation.AppendVary(context.Response, HeaderNames.Authorization);

        if (!HalNegotiation.TryNegotiate(context, out var representation, out var negotiationError))
        {
            context.Response.Headers.CacheControl = CachePolicy.PrivateNoStore.HeaderValue;
            return negotiationError;
        }

        var subject = context.User.GetClaim(Claims.Subject);
        if (!Guid.TryParse(subject, out var userId))
        {
            return InvalidTokenProblem(context, "The access token does not contain a valid subject.");
        }

        var user = await dispatcher
            .QueryAsync<GetCurrentUser, CurrentUserView?>(new GetCurrentUser(userId), cancellationToken)
            .ConfigureAwait(false);
        if (user is null)
        {
            return InvalidTokenProblem(context, "The authenticated user account no longer exists.");
        }

        var self = links.GetPathByName(context, RouteName)
            ?? throw new InvalidOperationException("The current user route was not found.");
        var resource = new CurrentUser(
            user.Id,
            user.DisplayName,
            user.GitHubLogin,
            user.AvatarUrl,
            user.Roles,
            new CurrentUserLinks(new Link(self)));
        return HalResults.Ok(context, resource, CachePolicy.PrivateNoStore, representation);
    }

    private static ProblemHttpResult InvalidTokenProblem(HttpContext context, string detail)
    {
        context.Response.Headers.CacheControl = CachePolicy.PrivateNoStore.HeaderValue;
        context.Response.Headers.WWWAuthenticate = "Bearer error=\"invalid_token\"";
        return TypedResults.Problem(
            detail: detail,
            statusCode: StatusCodes.Status401Unauthorized,
            title: "Invalid token",
            type: Problems.DefaultType);
    }
}
