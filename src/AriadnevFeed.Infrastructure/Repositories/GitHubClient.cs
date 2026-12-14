using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AriadnevFeed.Application.Repositories;
using AriadnevFeed.Domain.Repositories;
using AriadnevFeed.Infrastructure.Outbound;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AriadnevFeed.Infrastructure.Repositories;

/// <summary>
/// GitHub's GraphQL and Search APIs. The token is put on each request here and appears nowhere else: not in
/// a log line, a span, a metric or an exception.
/// </summary>
internal sealed partial class GitHubClient(
    HttpClient httpClient,
    GitHubRequestGate gate,
    IOptions<RepositoriesOptions> options,
    TimeProvider timeProvider,
    ILogger<GitHubClient> logger) : IGitHubRepositoryReader
{
    public const string ApiVersion = "2026-03-10";
    public const string TokenExpiryHeader = "github-authentication-token-expiration";
    public const int SearchPageSize = 100;
    public const int MaxSearchPage = 10;

    private const int MaxAttempts = 5;
    private const string GraphQlApi = "graphql";
    private const string SearchApi = "search";

    private static readonly JsonSerializerOptions SearchJson = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public async Task<IReadOnlyList<GitHubReadOutcome>> ReadByNodeIdsAsync(
        IReadOnlyList<GitHubNodeReference> repositories,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repositories);

        var outcomes = new List<GitHubReadOutcome>(repositories.Count);
        foreach (var batch in repositories.Chunk(GitHubGraphQlQueries.NodeBatchSize))
        {
            var query = GitHubGraphQlQueries.Nodes([.. batch.Select(repository => repository.NodeId)]);
            var answers = await QueryAsync(
                query,
                result => batch
                    .Select((repository, index) =>
                        ToOutcome(result.Node(index), repository.KnownName, result.ErrorsForNode(index)))
                    .ToArray(),
                cancellationToken).ConfigureAwait(false);
            outcomes.AddRange(answers);
        }

        return outcomes;
    }

    public async Task<IReadOnlyList<GitHubReadOutcome>> ResolveByNamesAsync(
        IReadOnlyList<RepositoryFullName> names,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(names);

        var outcomes = new List<GitHubReadOutcome>(names.Count);
        foreach (var batch in names.Chunk(GitHubGraphQlQueries.NameBatchSize))
        {
            var answers = await QueryAsync(
                GitHubGraphQlQueries.Names(batch),
                result => batch
                    .Select((name, index) =>
                    {
                        var alias = string.Create(CultureInfo.InvariantCulture, $"r{index}");
                        return ToOutcome(result.Alias(alias), name, result.ErrorsForAlias(alias));
                    })
                    .ToArray(),
                cancellationToken).ConfigureAwait(false);
            outcomes.AddRange(answers);
        }

        return outcomes;
    }

    public Task<GitHubSearchPage> SearchAsync(string query, int page, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(page, MaxSearchPage);

        var path = string.Create(
            CultureInfo.InvariantCulture,
            $"search/repositories?q={Uri.EscapeDataString(query)}&sort=stars&order=desc&per_page={SearchPageSize}&page={page}");

        return SendAsync(
            SearchApi,
            () => new HttpRequestMessage(HttpMethod.Get, Endpoint(path)),
            ReadSearch,
            cancellationToken);
    }

    private static GitHubSearchPage ReadSearch(MemoryStream body, HttpResponseHeaders headers)
    {
        var result = JsonSerializer.Deserialize<SearchResponse>(body, SearchJson);
        return result?.Items is { } items
            ? new GitHubSearchPage(
                result.TotalCount,
                result.IncompleteResults,
                [.. items.Select(item => item.ToData()).OfType<GitHubRepositoryData>()])
            : throw new JsonException("The search answer holds no items.");
    }

    private static GitHubReadOutcome ToOutcome(
        JsonElement node,
        RepositoryFullName? askedName,
        IReadOnlyList<string?> errorTypes)
    {
        if (node.ValueKind == JsonValueKind.Null)
        {
            // Only GitHub saying "not found" means the repository is gone; any other silence does not.
            return errorTypes.Count > 0 && errorTypes.All(type => string.Equals(type, "NOT_FOUND", StringComparison.Ordinal))
                ? GitHubReadOutcome.Missing
                : GitHubReadOutcome.Unavailable;
        }

        // A repository answered with errors inside it is incomplete, so none of it is used.
        if (errorTypes.Count > 0 || node.Deserialize<RepositoryNode>(JsonSerializerOptions.Web)?.ToData() is not { } data)
        {
            return GitHubReadOutcome.Unavailable;
        }

        var renamed = askedName is not null && !string.Equals(askedName.Key, data.Metadata.FullName.Key, StringComparison.Ordinal);
        return new GitHubReadOutcome(renamed ? GitHubReadStatus.Renamed : GitHubReadStatus.Found, data);
    }

    private Task<T> QueryAsync<T>(
        (string Query, IReadOnlyDictionary<string, object> Variables) query,
        Func<GraphQlResult, T> map,
        CancellationToken cancellationToken)
        where T : class =>
        SendAsync(
            GraphQlApi,
            () => new HttpRequestMessage(HttpMethod.Post, Endpoint("graphql"))
            {
                Content = JsonContent.Create(new { query = query.Query, variables = query.Variables }),
            },
            (body, headers) => ReadGraphQl(body, headers, map),
            cancellationToken);

    /// <summary>Returns <see langword="null"/> when GitHub refused the query for a rate limit.</summary>
    private T? ReadGraphQl<T>(MemoryStream body, HttpResponseHeaders headers, Func<GraphQlResult, T> map)
        where T : class
    {
        using var result = new GraphQlResult(JsonDocument.Parse(body));
        if (result.Errors.Any(IsRateLimitError) ||
            (!result.HasData && (headers.RetryAfter is not null || ReadInt(headers, "x-ratelimit-remaining") == 0)))
        {
            return null;
        }

        var rateLimit = result.Data.GetProperty("rateLimit");
        var remaining = rateLimit.GetProperty("remaining").GetInt32();
        gate.Budget.RecordPoints(
            rateLimit.GetProperty("cost").GetInt32(),
            remaining,
            rateLimit.GetProperty("resetAt").GetDateTimeOffset());
        RepositoriesTelemetry.GitHubPointsRemaining.Record(remaining);
        return map(result);
    }

    private static bool IsRateLimitError(GraphQlError error) =>
        string.Equals(error.Type, "RATE_LIMITED", StringComparison.Ordinal) ||
        (error.Message?.Contains("secondary rate limit", StringComparison.OrdinalIgnoreCase) ?? false);

    /// <summary>
    /// Sends one request at a time, waiting out the rate limits first. <paramref name="read"/> returns
    /// <see langword="null"/> when a successful status still carries a rate-limit refusal.
    /// </summary>
    private async Task<T> SendAsync<T>(
        string api,
        Func<HttpRequestMessage> createRequest,
        Func<MemoryStream, HttpResponseHeaders, T?> read,
        CancellationToken cancellationToken)
        where T : class
    {
        await gate.InFlight.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var unexplainedLimits = 0;
            int? status = null;
            for (var attempt = 1; attempt <= MaxAttempts; attempt++)
            {
                await WaitForBudgetAsync(api, cancellationToken).ConfigureAwait(false);
                using var exchange = await ExchangeAsync(api, createRequest, cancellationToken).ConfigureAwait(false);
                var response = exchange.Response;
                status = (int)response.StatusCode;
                RecordHeaders(api, response.Headers);

                if (response.StatusCode is not (HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests) &&
                    Read(api, exchange, read) is { } result)
                {
                    Count(api, "ok");
                    return result;
                }

                Count(api, "rate_limited");
                var delay = RetryDelay(response.Headers) ?? GitHubRateBudget.Backoff(++unexplainedLimits);
                LogRateLimited(api, status.Value, delay);
                gate.Budget.BlockFor(delay);
            }

            throw new GitHubReadException(GitHubFailure.RateLimited, status);
        }
        finally
        {
            gate.InFlight.Release();
        }
    }

    private T? Read<T>(string api, Exchange exchange, Func<MemoryStream, HttpResponseHeaders, T?> read)
        where T : class
    {
        var status = exchange.Response.StatusCode;
        if (status != HttpStatusCode.OK)
        {
            var failure = status switch
            {
                HttpStatusCode.Unauthorized => GitHubFailure.Unauthorized,
                >= HttpStatusCode.MultipleChoices and < HttpStatusCode.BadRequest => GitHubFailure.Redirected,
                _ => GitHubFailure.HttpStatus,
            };
            throw Fail(api, failure, (int)status);
        }

        try
        {
            return read(exchange.Body!, exchange.Response.Headers);
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw Fail(api, GitHubFailure.InvalidResponse, (int)status);
        }
    }

    /// <summary>Sends the request and, for a 200, reads the body within the time and size limits.</summary>
    private async Task<Exchange> ExchangeAsync(
        string api,
        Func<HttpRequestMessage> createRequest,
        CancellationToken cancellationToken)
    {
        var settings = options.Value.GitHub;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(settings.RequestTimeout);
        using var request = createRequest();
        ApplyHeaders(request, settings.Token.Trim());

        HttpResponseMessage? response = null;
        var handedOver = false;
        try
        {
            response = await httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            MemoryStream? body = null;
            if (response.StatusCode == HttpStatusCode.OK)
            {
                body = await OutboundHttp
                    .ReadBoundedBodyAsync(response.Content, settings.MaxResponseBytes, timeout.Token)
                    .ConfigureAwait(false)
                    ?? throw Fail(api, GitHubFailure.ResponseTooLarge, (int)HttpStatusCode.OK);
            }

            handedOver = true;
            return new Exchange(response, body);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw Fail(api, GitHubFailure.Timeout);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
                                          exception is HttpRequestException or IOException or InvalidDataException)
        {
            throw Fail(api, IsBlockedAddress(exception) ? GitHubFailure.BlockedAddress : GitHubFailure.Transport);
        }
        finally
        {
            if (!handedOver)
            {
                response?.Dispose();
            }
        }
    }

    private static bool IsBlockedAddress(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is BlockedFeedAddressException)
            {
                return true;
            }
        }

        return false;
    }

    private Uri Endpoint(string path)
    {
        var baseUrl = options.Value.GitHub.ApiBaseUrl;
        return new Uri(new Uri(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/", UriKind.Absolute), path);
    }

    private static void ApplyHeaders(HttpRequestMessage request, string token)
    {
        request.Headers.TryAddWithoutValidation("User-Agent", OutboundHttp.UserAgent);
        request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
        request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", ApiVersion);
        if (token.Length > 0)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
    }

    private async Task WaitForBudgetAsync(string api, CancellationToken cancellationToken)
    {
        while (true)
        {
            var delay = string.Equals(api, SearchApi, StringComparison.Ordinal)
                ? gate.Budget.DelayBeforeSearch()
                : gate.Budget.DelayBeforeQuery();
            if (delay <= TimeSpan.Zero)
            {
                return;
            }

            LogWaiting(api, delay);
            await Task.Delay(delay, timeProvider, cancellationToken).ConfigureAwait(false);
        }
    }

    private void RecordHeaders(string api, HttpResponseHeaders headers)
    {
        if (string.Equals(api, SearchApi, StringComparison.Ordinal) &&
            ReadInt(headers, "x-ratelimit-remaining") is { } remaining &&
            ReadReset(headers) is { } resetAt)
        {
            gate.Budget.RecordSearches(remaining, resetAt);
        }

        // GitHub does not document the value's format, so a value that does not parse reports nothing.
        if (headers.TryGetValues(TokenExpiryHeader, out var values) &&
            DateTimeOffset.TryParse(
                values.First().Replace(" UTC", "Z", StringComparison.Ordinal),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal,
                out var expiresAt))
        {
            RepositoriesTelemetry.GitHubTokenExpiresInDays.Record((expiresAt - timeProvider.GetUtcNow()).TotalDays);
        }
    }

    /// <summary>How long GitHub said to wait, or <see langword="null"/> when it did not say.</summary>
    private TimeSpan? RetryDelay(HttpResponseHeaders headers)
    {
        var now = timeProvider.GetUtcNow();
        if (headers.RetryAfter?.Delta is { } delta)
        {
            return delta;
        }

        if (headers.RetryAfter?.Date is { } date)
        {
            return date > now ? date - now : TimeSpan.Zero;
        }

        // The reset time comes with most answers; it only explains a refusal when the window is used up.
        return ReadInt(headers, "x-ratelimit-remaining") == 0 && ReadReset(headers) is { } resetAt && resetAt > now
            ? resetAt - now
            : null;
    }

    private static int? ReadInt(HttpResponseHeaders headers, string name) =>
        headers.TryGetValues(name, out var values) &&
        int.TryParse(values.First(), NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;

    private static DateTimeOffset? ReadReset(HttpResponseHeaders headers) =>
        headers.TryGetValues("x-ratelimit-reset", out var values) &&
        long.TryParse(values.First(), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : null;

    private static void Count(string api, string outcome) =>
        RepositoriesTelemetry.GitHubRequests.Add(
            1,
            new KeyValuePair<string, object?>("api", api),
            new KeyValuePair<string, object?>("outcome", outcome));

    private GitHubReadException Fail(string api, GitHubFailure failure, int? status = null)
    {
        Count(api, "failed");
        LogFailed(api, failure, status);
        return new GitHubReadException(failure, status);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Waiting {Delay} before the next GitHub {Api} request.")]
    private partial void LogWaiting(string api, TimeSpan delay);

    [LoggerMessage(Level = LogLevel.Warning, Message = "GitHub limited a {Api} request (HTTP {Status}); trying again after {Delay}.")]
    private partial void LogRateLimited(string api, int status, TimeSpan delay);

    [LoggerMessage(Level = LogLevel.Warning, Message = "GitHub {Api} request failed: {Failure} (HTTP {Status}).")]
    private partial void LogFailed(string api, GitHubFailure failure, int? status);

    private sealed record Exchange(HttpResponseMessage Response, MemoryStream? Body) : IDisposable
    {
        public void Dispose()
        {
            Body?.Dispose();
            Response.Dispose();
        }
    }

    private sealed class GraphQlResult(JsonDocument document) : IDisposable
    {
        public IReadOnlyList<GraphQlError> Errors { get; } =
            document.RootElement.TryGetProperty("errors", out var errors)
                ? errors.Deserialize<GraphQlError[]>(JsonSerializerOptions.Web) ?? []
                : [];

        public bool HasData =>
            document.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object;

        public JsonElement Data => document.RootElement.GetProperty("data");

        public JsonElement Node(int index) => Data.GetProperty("nodes").EnumerateArray().ElementAtOrDefault(index) switch
        {
            { ValueKind: JsonValueKind.Undefined } => throw new JsonException("The answer holds fewer nodes than asked."),
            var node => node,
        };

        public JsonElement Alias(string alias) => Data.GetProperty(alias);

        public IReadOnlyList<string?> ErrorsForNode(int index) =>
        [
            .. Errors
                .Where(error => error.Path is [var root, var position, ..] &&
                                IsName(root, "nodes") &&
                                position.ValueKind == JsonValueKind.Number && position.GetInt32() == index)
                .Select(error => error.Type),
        ];

        public IReadOnlyList<string?> ErrorsForAlias(string alias) =>
        [
            .. Errors.Where(error => error.Path is [var root, ..] && IsName(root, alias)).Select(error => error.Type),
        ];

        public void Dispose() => document.Dispose();

        private static bool IsName(JsonElement element, string name) =>
            element.ValueKind == JsonValueKind.String && element.ValueEquals(name);
    }

    private sealed record GraphQlError(string? Type, string? Message, JsonElement[]? Path);

    private sealed record Named(string? Name);

    private sealed record Licence(string? SpdxId);

    private sealed record TopicNode(Named? Topic);

    private sealed record TopicList(TopicNode[]? Nodes);

    private sealed record RepositoryNode(
        string? Id,
        string? NameWithOwner,
        string? Description,
        string? HomepageUrl,
        bool IsFork,
        bool IsArchived,
        bool IsDisabled,
        bool IsMirror,
        int? StargazerCount,
        int? ForkCount,
        DateTimeOffset? CreatedAt,
        Named? PrimaryLanguage,
        Licence? LicenseInfo,
        TopicList? RepositoryTopics)
    {
        public GitHubRepositoryData? ToData() =>
            Name(Id, NameWithOwner) is { } name && StargazerCount >= 0 && ForkCount >= 0 && CreatedAt is { } createdAt
                ? new GitHubRepositoryData(
                    Id!,
                    new RepositoryMetadata(
                        name,
                        Description,
                        PrimaryLanguage?.Name,
                        [.. (RepositoryTopics?.Nodes ?? []).Select(node => node.Topic?.Name).OfType<string>()],
                        LicenseInfo?.SpdxId,
                        string.IsNullOrWhiteSpace(HomepageUrl) ? null : HomepageUrl,
                        IsFork,
                        IsArchived,
                        StargazerCount.Value,
                        ForkCount.Value,
                        createdAt),
                    IsDisabled,
                    IsMirror)
                : null;
    }

    private sealed record SearchResponse(int TotalCount, bool IncompleteResults, SearchItem[]? Items);

    private sealed record SearchItem(
        string? NodeId,
        string? FullName,
        string? Description,
        string? Language,
        string[]? Topics,
        Licence? License,
        string? Homepage,
        bool Fork,
        bool Archived,
        bool Disabled,
        string? MirrorUrl,
        int? StargazersCount,
        int? ForksCount,
        DateTimeOffset? CreatedAt)
    {
        public GitHubRepositoryData? ToData() =>
            Name(NodeId, FullName) is { } name && StargazersCount >= 0 && ForksCount >= 0 && CreatedAt is { } createdAt
                ? new GitHubRepositoryData(
                    NodeId!,
                    new RepositoryMetadata(
                        name,
                        Description,
                        Language,
                        Topics ?? [],
                        License?.SpdxId,
                        string.IsNullOrWhiteSpace(Homepage) ? null : Homepage,
                        Fork,
                        Archived,
                        StargazersCount.Value,
                        ForksCount.Value,
                        createdAt),
                    Disabled,
                    !string.IsNullOrWhiteSpace(MirrorUrl))
                : null;
    }

    /// <summary>The repository's name, or <see langword="null"/> when the identifier or the name is unusable.</summary>
    private static RepositoryFullName? Name(string? nodeId, string? fullName) =>
        !string.IsNullOrWhiteSpace(nodeId) && fullName?.Split('/') is [var owner, var repository] &&
        RepositoryFullName.TryCreate(owner, repository, out var name)
            ? name
            : null;
}
