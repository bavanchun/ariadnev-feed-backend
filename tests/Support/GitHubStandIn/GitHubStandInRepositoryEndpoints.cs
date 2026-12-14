using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;

namespace AriadnevFeed.Tests.GitHubStandIn;

/// <summary>The repository reads of GitHub's GraphQL and Search APIs, answered from the fixtures.</summary>
internal static class GitHubStandInRepositoryEndpoints
{
    public static async Task<IResult> HandleGraphQlAsync(
        HttpContext context,
        GitHubStandInState state,
        CancellationToken cancellationToken)
    {
        using var inFlight = state.EnterApiRequest(context.Request);
        state.GraphQlRequested?.Invoke();
        if (await RefuseAsync(context, state, cancellationToken).ConfigureAwait(false) is { } refusal)
        {
            return refusal;
        }

        if (state.GraphQlAnswer is { } answer)
        {
            return Results.Text(answer, "application/json");
        }

        using var request = await JsonDocument
            .ParseAsync(context.Request.Body, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var variables = request.RootElement.GetProperty("variables");
        var data = new Dictionary<string, object?>(StringComparer.Ordinal);
        var errors = new List<object>();

        if (variables.TryGetProperty("ids", out var ids))
        {
            var nodes = new List<object?>();
            foreach (var id in ids.EnumerateArray().Select(element => element.GetString()))
            {
                var repository = state.Repositories
                    .FirstOrDefault(candidate => string.Equals(candidate.NodeId, id, StringComparison.Ordinal));
                if (repository is null)
                {
                    errors.Add(NotFound("nodes", nodes.Count));
                }

                nodes.Add(repository is null ? null : ToNode(repository));
            }

            data["nodes"] = nodes;
        }
        else
        {
            for (var index = 0; variables.TryGetProperty(Numbered("o", index), out var owner); index++)
            {
                var asked = $"{owner.GetString()}/{variables.GetProperty(Numbered("n", index)).GetString()}";
                var repository = state.Repositories.FirstOrDefault(candidate =>
                    string.Equals(candidate.FullName, asked, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(candidate.PreviousFullName, asked, StringComparison.OrdinalIgnoreCase));
                var alias = Numbered("r", index);
                if (repository is null)
                {
                    errors.Add(NotFound(alias));
                }

                data[alias] = repository is null ? null : ToNode(repository);
            }
        }

        var remaining = state.SpendPoint();
        var resetAt = state.RateLimitResetAt;
        data["rateLimit"] = new { cost = 1, remaining, resetAt };
        WriteRateLimitHeaders(context.Response, "graphql", remaining, resetAt);
        return errors.Count == 0 ? Results.Json(new { data }) : Results.Json(new { data, errors });
    }

    public static async Task<IResult> HandleSearchAsync(
        HttpContext context,
        GitHubStandInState state,
        CancellationToken cancellationToken)
    {
        using var inFlight = state.EnterApiRequest(context.Request);
        if (await RefuseAsync(context, state, cancellationToken).ConfigureAwait(false) is { } refusal)
        {
            return refusal;
        }

        var page = ReadNumber(context.Request.Query["page"], 1);
        var perPage = Math.Clamp(ReadNumber(context.Request.Query["per_page"], 30), 1, 100);
        var found = state.SearchFindsNothing ? [] : state.Repositories;
        var items = found
            .OrderByDescending(repository => repository.Stars)
            .Skip((page - 1) * perPage)
            .Take(perPage)
            .Select(ToSearchItem)
            .ToArray();

        WriteRateLimitHeaders(context.Response, "search", state.SearchRemaining, state.RateLimitResetAt);
        return Results.Json(new
        {
            total_count = found.Count,
            incomplete_results = false,
            items,
        });
    }

    private static async Task<IResult?> RefuseAsync(
        HttpContext context,
        GitHubStandInState state,
        CancellationToken cancellationToken)
    {
        if (state.ApiResponseDelay > TimeSpan.Zero)
        {
            await Task.Delay(state.ApiResponseDelay, cancellationToken).ConfigureAwait(false);
        }

        if (!AuthenticationHeaderValue.TryParse(context.Request.Headers.Authorization.ToString(), out var header) ||
            !string.Equals(header.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(header.Parameter, state.ApiToken, StringComparison.Ordinal))
        {
            return Results.Json(new { message = "Bad credentials" }, statusCode: StatusCodes.Status401Unauthorized);
        }

        if (state.TokenExpiration is { } expiration)
        {
            context.Response.Headers["github-authentication-token-expiration"] = expiration;
        }

        if (state.TakeSecondaryLimit() is { } limit)
        {
            if (limit.RetryAfter is { } retryAfter)
            {
                context.Response.Headers.RetryAfter =
                    ((int)retryAfter.TotalSeconds).ToString(CultureInfo.InvariantCulture);
            }

            return Results.Json(
                new { message = "You have exceeded a secondary rate limit." },
                statusCode: StatusCodes.Status403Forbidden);
        }

        return null;
    }

    private static void WriteRateLimitHeaders(HttpResponse response, string resource, int remaining, DateTimeOffset resetAt)
    {
        response.Headers["x-ratelimit-resource"] = resource;
        response.Headers["x-ratelimit-remaining"] = remaining.ToString(CultureInfo.InvariantCulture);
        response.Headers["x-ratelimit-reset"] = resetAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
    }

    private static string Numbered(string prefix, int index) =>
        prefix + index.ToString(CultureInfo.InvariantCulture);

    private static int ReadNumber(string? value, int fallback) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0
            ? number
            : fallback;

    private static object NotFound(params object[] path) =>
        new { type = "NOT_FOUND", path, message = "Could not resolve to a Repository." };

    private static object ToNode(StandInRepository repository) => new
    {
        id = repository.NodeId,
        nameWithOwner = repository.FullName,
        description = repository.Description,
        homepageUrl = repository.Homepage,
        isFork = repository.Fork,
        isArchived = repository.Archived,
        isDisabled = repository.Disabled,
        isMirror = repository.Mirror is not null,
        stargazerCount = repository.Stars,
        forkCount = repository.Forks,
        createdAt = repository.CreatedAt,
        primaryLanguage = repository.Language is null ? null : new { name = repository.Language },
        licenseInfo = repository.Licence is null ? null : new { spdxId = repository.Licence },
        repositoryTopics = new { nodes = repository.Topics.Select(name => new { topic = new { name } }).ToArray() },
    };

    private static object ToSearchItem(StandInRepository repository) => new
    {
        node_id = repository.NodeId,
        full_name = repository.FullName,
        description = repository.Description,
        language = repository.Language,
        topics = repository.Topics,
        license = repository.Licence is null ? null : new { spdx_id = repository.Licence },
        homepage = repository.Homepage,
        fork = repository.Fork,
        archived = repository.Archived,
        disabled = repository.Disabled,
        mirror_url = repository.Mirror,
        stargazers_count = repository.Stars,
        forks_count = repository.Forks,
        created_at = repository.CreatedAt,
    };
}
