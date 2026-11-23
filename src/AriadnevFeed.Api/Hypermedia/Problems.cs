using Microsoft.AspNetCore.Http.HttpResults;

namespace AriadnevFeed.Api.Hypermedia;

public static class Problems
{
    public const string MediaType = "application/problem+json";
    public const string DefaultType = "about:blank";

    public static ProblemHttpResult BadRequest(
        string title,
        string? detail = null,
        IDictionary<string, string[]>? errors = null)
    {
        Dictionary<string, object?>? extensions = errors is { Count: > 0 }
            ? new Dictionary<string, object?>(StringComparer.Ordinal) { ["errors"] = errors }
            : null;
        return TypedResults.Problem(
            detail: detail,
            statusCode: StatusCodes.Status400BadRequest,
            title: title,
            type: DefaultType,
            extensions: extensions);
    }

    public static ProblemHttpResult NotFound(string title, string? detail = null) =>
        TypedResults.Problem(
            detail: detail,
            statusCode: StatusCodes.Status404NotFound,
            title: title,
            type: DefaultType);

    public static ProblemHttpResult NotAcceptable(
        string title = "No supported representation",
        string? detail = null) =>
        TypedResults.Problem(
            detail: detail,
            statusCode: StatusCodes.Status406NotAcceptable,
            title: title,
            type: DefaultType);
}
