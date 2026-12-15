using System.Globalization;
using AriadnevFeed.Api.Hypermedia;
using AriadnevFeed.Application;
using AriadnevFeed.Application.Repositories.Queries;
using AriadnevFeed.Domain.Repositories;
using Microsoft.AspNetCore.Mvc;

namespace AriadnevFeed.Api.Repositories;

internal static class RankingEndpoints
{
    internal const string RouteName = "getRanking";
    internal const string RoutePattern = "/rankings/{period}";

    private static readonly CachePolicy RankingCachePolicy = CachePolicy.Public(TimeSpan.FromSeconds(300));

    private static readonly Dictionary<string, RankingPeriod> Periods =
        Enum.GetValues<RankingPeriod>().ToDictionary(period => period.ToKey(), StringComparer.Ordinal);

    public static IReadOnlyCollection<string> PeriodKeys => Periods.Keys;

    public static RouteGroupBuilder MapRankingEndpoints(this RouteGroupBuilder group)
    {
        ArgumentNullException.ThrowIfNull(group);

        group.MapGet(RoutePattern, GetAsync)
            .WithName(RouteName)
            .WithSummary("Get a ranking")
            .WithDescription(
                "Returns the latest published ranking of repositories by net star gain over the period, best first. " +
                "Only the first 100 places can be read, paginated with an opaque cursor. Answers 404 with the " +
                "ranking-not-published problem type while the period has no publication yet.")
            .Produces<Ranking>(StatusCodes.Status200OK, HalNegotiation.HalForms, HalNegotiation.Hal)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status406NotAcceptable)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        return group;
    }

    private static async Task<IResult> GetAsync(
        string period,
        HttpContext context,
        Dispatcher dispatcher,
        LinkGenerator links,
        [FromQuery(Name = "cursor")] string? cursor,
        [FromQuery(Name = "limit")] string? limit,
        CancellationToken cancellationToken)
    {
        if (!HalNegotiation.TryNegotiate(context, out var representation, out var negotiationError))
        {
            return negotiationError;
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (!Periods.TryGetValue(period, out var parsedPeriod))
        {
            errors["period"] = [$"The period must be one of {string.Join(", ", Periods.Keys)}."];
        }

        var after = ParseCursor(context.Request.Query["cursor"].Count, cursor, errors);
        var parsedLimit = ParseLimit(context.Request.Query["limit"].Count, limit, errors);
        if (errors.Count > 0)
        {
            return Problems.BadRequest(
                errors.Count > 1 ? "Invalid request parameters" : "Invalid " + errors.Keys.Single(),
                "One or more request parameters are invalid.",
                errors);
        }

        var result = await dispatcher
            .QueryAsync<GetRanking, RankingResult>(new GetRanking(parsedPeriod, after, parsedLimit), cancellationToken)
            .ConfigureAwait(false);
        switch (result.Outcome)
        {
            case RankingOutcome.NotPublished:
                return Problems.RankingNotPublished(
                    $"No {period} ranking is published yet; its history is still being collected.");
            case RankingOutcome.UnknownPosition:
                return Problems.BadRequest(
                    "Invalid cursor",
                    "The cursor names no place in a published ranking of this period.",
                    new Dictionary<string, string[]>(StringComparer.Ordinal)
                    {
                        ["cursor"] = ["The cursor parameter is invalid or malformed."],
                    });
        }

        var page = result.Page ?? throw new InvalidOperationException("A found ranking carries its page.");
        var resource = RepositoryMapping.ToRanking(page, parsedLimit, cursor, RepositoryRouting.Paths(context, links));
        return HalResults.Ok(context, resource, RankingCachePolicy, representation);
    }

    private static RankingPosition? ParseCursor(int queryCount, string? cursor, Dictionary<string, string[]> errors)
    {
        if (queryCount == 0)
        {
            return null;
        }

        if (queryCount > 1)
        {
            errors["cursor"] = ["Only one cursor parameter may be specified."];
            return null;
        }

        if (cursor is null || cursor.Length > RepositoryCursors.MaxLength ||
            !RepositoryCursors.TryDecodeRanking(cursor, out var position))
        {
            errors["cursor"] = ["The cursor parameter is invalid or malformed."];
            return null;
        }

        return position;
    }

    private static int ParseLimit(int queryCount, string? limit, Dictionary<string, string[]> errors)
    {
        if (queryCount == 0)
        {
            return GetRanking.DefaultLimit;
        }

        if (queryCount == 1 &&
            int.TryParse(limit, NumberStyles.None, CultureInfo.InvariantCulture, out var candidate) &&
            candidate is >= GetRanking.MinLimit and <= GetRanking.MaxLimit)
        {
            return candidate;
        }

        errors["limit"] =
        [
            string.Create(
                CultureInfo.InvariantCulture,
                $"Limit must be a single integer between {GetRanking.MinLimit} and {GetRanking.MaxLimit}."),
        ];
        return GetRanking.DefaultLimit;
    }
}
