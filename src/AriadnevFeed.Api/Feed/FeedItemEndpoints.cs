using System.Globalization;
using AriadnevFeed.Api.Hypermedia;
using AriadnevFeed.Application;
using AriadnevFeed.Application.Feed;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace AriadnevFeed.Api.Feed;

internal static class FeedItemEndpoints
{
    internal const string ListRouteName = "listFeedItems";
    internal const string GetRouteName = "getFeedItem";
    internal const int MaxCursorLength = 200;

    private static readonly CachePolicy FeedCachePolicy = CachePolicy.Public(TimeSpan.FromSeconds(60));

    public static RouteGroupBuilder MapFeedEndpoints(this RouteGroupBuilder group)
    {
        ArgumentNullException.ThrowIfNull(group);

        group.MapGet("/feed/items", ListAsync)
            .WithName(ListRouteName)
            .WithSummary("List feed items")
            .WithDescription("Returns a page of feed items ordered newest first by listing time and identifier, paginated with an opaque cursor.")
            .Produces<FeedItemCollectionResource>(StatusCodes.Status200OK, HalNegotiation.HalForms, HalNegotiation.Hal)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status406NotAcceptable)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        group.MapGet("/feed/items/{id:guid}", GetAsync)
            .WithName(GetRouteName)
            .WithSummary("Get a feed item")
            .WithDescription("Returns a single feed item with its embedded source and links to the original article and collection.")
            .Produces<FeedItem>(StatusCodes.Status200OK, HalNegotiation.HalForms, HalNegotiation.Hal)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status406NotAcceptable)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        return group;
    }

    private static async Task<IResult> ListAsync(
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

        if (!TryParseQuery(context, cursor, limit, out var after, out var normalizedCursor, out var parsedLimit, out var validationError))
        {
            return validationError;
        }

        var page = await dispatcher
            .QueryAsync<ListFeedItems, FeedItemPage>(new ListFeedItems(after, parsedLimit), cancellationToken)
            .ConfigureAwait(false);
        var collectionPath = links.GetPathByName(context, ListRouteName)
            ?? throw new InvalidOperationException("The feed item collection route was not found.");
        var resource = FeedItemMapping.ToCollection(
            page,
            parsedLimit,
            collectionPath,
            normalizedCursor,
            id => links.GetPathByName(context, GetRouteName, new { id })
                ?? throw new InvalidOperationException("The feed item route was not found."));
        return HalResults.Ok(context, resource, FeedCachePolicy, representation);
    }

    private static async Task<IResult> GetAsync(
        Guid id,
        HttpContext context,
        Dispatcher dispatcher,
        LinkGenerator links,
        CancellationToken cancellationToken)
    {
        if (!HalNegotiation.TryNegotiate(context, out var representation, out var negotiationError))
        {
            return negotiationError;
        }

        var item = await dispatcher
            .QueryAsync<GetFeedItem, FeedItemView?>(new GetFeedItem(id), cancellationToken)
            .ConfigureAwait(false);
        if (item is null)
        {
            return Problems.NotFound("Feed item not found", "No feed item matched the requested identifier.");
        }

        var itemPath = links.GetPathByName(context, GetRouteName, new { id = item.Id })
            ?? throw new InvalidOperationException("The feed item route was not found.");
        var collectionPath = links.GetPathByName(context, ListRouteName)
            ?? throw new InvalidOperationException("The feed item collection route was not found.");
        var resource = FeedItemMapping.ToItem(item, itemPath, collectionPath);
        return HalResults.Ok(context, resource, FeedCachePolicy, representation);
    }

    private static bool TryParseQuery(
        HttpContext context,
        string? cursor,
        string? limit,
        out FeedItemPosition? after,
        out string? normalizedCursor,
        out int parsedLimit,
        out IResult error)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        ParseCursor(context.Request.Query["cursor"].Count, cursor, errors, out after, out normalizedCursor);
        ParseLimit(context.Request.Query["limit"].Count, limit, errors, out parsedLimit);

        if (errors.Count == 0)
        {
            error = null!;
            return true;
        }

        error = BuildQueryValidationError(errors);
        return false;
    }

    private static void ParseCursor(
        int queryCount,
        string? cursor,
        Dictionary<string, string[]> errors,
        out FeedItemPosition? after,
        out string? normalizedCursor)
    {
        after = null;
        normalizedCursor = null;

        if (queryCount > 1)
        {
            errors["cursor"] = ["Only one cursor parameter may be specified."];
            return;
        }

        if (queryCount == 0)
        {
            return;
        }

        if (string.IsNullOrEmpty(cursor) ||
            cursor.Length > MaxCursorLength ||
            !CursorCodec.TryDecode(cursor, out var position))
        {
            errors["cursor"] = ["The cursor parameter is invalid or malformed."];
            return;
        }

        after = new FeedItemPosition(position.Timestamp, position.Id);
        normalizedCursor = cursor;
    }

    private static void ParseLimit(
        int queryCount,
        string? limit,
        Dictionary<string, string[]> errors,
        out int parsedLimit)
    {
        parsedLimit = ListFeedItems.DefaultLimit;

        if (queryCount > 1)
        {
            errors["limit"] = ["Only one limit parameter may be specified."];
            return;
        }

        if (queryCount == 0)
        {
            return;
        }

        if (!int.TryParse(limit, NumberStyles.None, CultureInfo.InvariantCulture, out var candidate) ||
            candidate is < ListFeedItems.MinLimit or > ListFeedItems.MaxLimit)
        {
            errors["limit"] =
            [
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Limit must be an integer between {ListFeedItems.MinLimit} and {ListFeedItems.MaxLimit}."),
            ];
            return;
        }

        parsedLimit = candidate;
    }

    private static ProblemHttpResult BuildQueryValidationError(Dictionary<string, string[]> errors)
    {
        var title = errors.Count > 1
            ? "Invalid query parameters"
            : errors.ContainsKey("cursor")
                ? "Invalid cursor"
                : "Invalid limit";
        var detail = errors.Count > 1
            ? "One or more query parameters are invalid."
            : errors.ContainsKey("cursor")
                ? "The cursor parameter could not be decoded."
                : "The limit parameter must be an integer between 1 and 50.";
        return Problems.BadRequest(title, detail, errors);
    }
}
