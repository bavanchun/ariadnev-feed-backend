using AriadnevFeed.Api.Hypermedia;
using AriadnevFeed.Application;
using AriadnevFeed.Application.Repositories.Queries;
using AriadnevFeed.Domain.Repositories;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace AriadnevFeed.Api.Repositories;

internal static class RepositoryEndpoints
{
    internal const string RouteName = "getRepository";
    internal const string StarHistoryRouteName = "getStarHistory";
    internal const string RoutePattern = "/repositories/{owner}/{name}";
    internal const string StarHistoryRoutePattern = RoutePattern + "/star-history";

    private static readonly CachePolicy RepositoryCachePolicy = CachePolicy.Public(TimeSpan.FromSeconds(300));
    private static readonly CachePolicy StarHistoryCachePolicy = CachePolicy.Public(TimeSpan.FromSeconds(3600));

    public static RouteGroupBuilder MapRepositoryEndpoints(this RouteGroupBuilder group)
    {
        ArgumentNullException.ThrowIfNull(group);

        group.MapGet(RoutePattern, GetAsync)
            .WithName(RouteName)
            .WithSummary("Get a repository")
            .WithDescription(
                "Returns a tracked GitHub repository with its star figures, weekly place and related repositories. " +
                "A former name answers with the current one in the self link.")
            .Produces<Repository>(StatusCodes.Status200OK, HalNegotiation.HalForms, HalNegotiation.Hal)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status406NotAcceptable)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        group.MapGet(StarHistoryRoutePattern, GetStarHistoryAsync)
            .WithName(StarHistoryRouteName)
            .WithSummary("Get a repository's star history")
            .WithDescription(
                "Returns up to 366 days of a repository's stored star counts, newest window first. Counts are daily, " +
                "and Mondays only where the history is older than 13 months. Follow the previous link for older windows.")
            .Produces<StarHistory>(StatusCodes.Status200OK, HalNegotiation.HalForms, HalNegotiation.Hal)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status406NotAcceptable)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        return group;
    }

    private static async Task<IResult> GetAsync(
        string owner,
        string name,
        HttpContext context,
        Dispatcher dispatcher,
        LinkGenerator links,
        CancellationToken cancellationToken)
    {
        if (!HalNegotiation.TryNegotiate(context, out var representation, out var negotiationError))
        {
            return negotiationError;
        }

        var errors = NameErrors(owner, name);
        if (errors.Count > 0)
        {
            return Problems.BadRequest(
                errors.Count > 1 ? "Invalid request parameters" : "Invalid " + errors.Keys.Single(),
                "One or more request parameters are invalid.",
                errors);
        }

        var fullName = RepositoryFullName.Create(owner, name);

        var repository = await dispatcher
            .QueryAsync<GetRepository, RepositoryView?>(new GetRepository(fullName), cancellationToken)
            .ConfigureAwait(false);
        if (repository is null)
        {
            return NotFound();
        }

        var resource = RepositoryMapping.ToRepository(repository, RepositoryRouting.Paths(context, links));
        return HalResults.Ok(context, resource, RepositoryCachePolicy, representation);
    }

    private static async Task<IResult> GetStarHistoryAsync(
        string owner,
        string name,
        HttpContext context,
        Dispatcher dispatcher,
        LinkGenerator links,
        [FromQuery(Name = "cursor")] string? cursor,
        CancellationToken cancellationToken)
    {
        if (!HalNegotiation.TryNegotiate(context, out var representation, out var negotiationError))
        {
            return negotiationError;
        }

        var errors = NameErrors(owner, name);

        DateOnly? windowEnd = null;
        var cursorCount = context.Request.Query["cursor"].Count;
        if (cursorCount > 0)
        {
            if (cursorCount == 1 && cursor is not null && cursor.Length <= RepositoryCursors.MaxLength &&
                RepositoryCursors.TryDecodeStarHistory(cursor, out var end))
            {
                windowEnd = end;
            }
            else
            {
                errors["cursor"] = [InvalidCursorDetail];
            }
        }

        if (errors.Count > 0)
        {
            return Problems.BadRequest(
                errors.Count > 1 ? "Invalid request parameters" : "Invalid " + errors.Keys.Single(),
                "One or more request parameters are invalid.",
                errors);
        }

        var result = await dispatcher
            .QueryAsync<GetStarHistory, StarHistoryResult>(
                new GetStarHistory(RepositoryFullName.Create(owner, name), windowEnd),
                cancellationToken)
            .ConfigureAwait(false);
        switch (result.Outcome)
        {
            case StarHistoryOutcome.NotFound:
                return NotFound();
            case StarHistoryOutcome.WindowOutOfRange:
                return Problems.BadRequest(
                    "Invalid cursor",
                    "The cursor names a window outside this repository's history.",
                    new Dictionary<string, string[]>(StringComparer.Ordinal) { ["cursor"] = [InvalidCursorDetail] });
        }

        var resource = RepositoryMapping.ToStarHistory(result.History!, cursor, RepositoryRouting.Paths(context, links));
        return HalResults.Ok(context, resource, StarHistoryCachePolicy, representation);
    }

    private const string InvalidCursorDetail = "The cursor parameter is invalid or malformed.";

    private static Dictionary<string, string[]> NameErrors(string owner, string name)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (!RepositoryFullName.IsValidOwner(owner))
        {
            errors["owner"] = ["The owner must be a valid GitHub account name."];
        }

        if (!RepositoryFullName.IsValidName(name))
        {
            errors["name"] = ["The name must be a valid GitHub repository name."];
        }

        return errors;
    }

    private static ProblemHttpResult NotFound() =>
        Problems.NotFound("Repository not found", "No tracked repository has this name.");
}
