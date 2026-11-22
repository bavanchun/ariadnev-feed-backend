using System.Text.Json;
using Microsoft.Net.Http.Headers;

namespace AriadnevFeed.Api.Hypermedia;

internal static class RootEndpoint
{
    internal const string HalForms = "application/prs.hal-forms+json";
    internal const string Hal = "application/hal+json";

    private static readonly JsonSerializerOptions HalFormsOptions = CreateOptions(includeTemplates: true);
    private static readonly JsonSerializerOptions HalOptions = CreateOptions(includeTemplates: false);

    public static IResult Get(HttpContext context, LinkGenerator links)
    {
        context.Response.Headers.Vary = HeaderNames.Accept;
        IList<MediaTypeHeaderValue> accepted;
        try
        {
            accepted = context.Request.GetTypedHeaders().Accept;
        }
        catch (FormatException)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid Accept header");
        }

        var formsQuality = Quality(accepted, HalForms);
        var halQuality = Quality(accepted, Hal);
        if (formsQuality == 0 && halQuality == 0)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status406NotAcceptable, title: "No supported representation");
        }

        var self = links.GetPathByName(context, "getRoot")
            ?? throw new InvalidOperationException("The root route was not found.");
        var root = new Resource(new RootLinks(new Link(self)));
        return formsQuality >= halQuality
            ? TypedResults.Json(root, HalFormsOptions, HalForms)
            : TypedResults.Json(root, HalOptions, Hal);
    }

    private static double Quality(IList<MediaTypeHeaderValue> accepted, string mediaType)
    {
        if (accepted.Count == 0)
        {
            return 1;
        }

        var candidate = MediaTypeHeaderValue.Parse(mediaType);
        return accepted.Where(candidate.IsSubsetOf)
            .OrderBy(range => range.MatchesAllTypes)
            .ThenBy(range => range.MatchesAllSubTypes)
            .ThenByDescending(range => range.Quality ?? 1)
            .Select(range => range.Quality ?? 1)
            .FirstOrDefault();
    }

    private static JsonSerializerOptions CreateOptions(bool includeTemplates)
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            Converters = { new ResourceConverter(includeTemplates) },
        };
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
}
