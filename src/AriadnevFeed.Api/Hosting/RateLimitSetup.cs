using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.RateLimiting;
using AriadnevFeed.Api.Hypermedia;
using AriadnevFeed.Api.Identity;
using AriadnevFeed.ServiceDefaults;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using OpenIddict.Server.AspNetCore;
using OpenIddict.Validation;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace AriadnevFeed.Api.Hosting;

// Implements fixed-window partitioned rate limiting and emits RateLimit-Policy, RateLimit,
// and Retry-After headers per draft-ietf-httpapi-ratelimit-headers-12.
internal static class RateLimitSetup
{
    internal const string SectionName = "RateLimits";
    internal const string RestPolicyName = "rest";
    internal const string NavigationPolicyName = "navigation";
    internal const string UnauthenticatedClientPolicyName = "oauth-unauthenticated";
    internal const string AuthenticatedClientPolicyName = "oauth-client";
    internal const string UserInfoPolicyName = "oauth-userinfo";

    private const string TokenPath = "/v1/connect/token";
    private const string RevocationPath = "/v1/connect/revoke";
    private const string UserInfoPath = "/v1/connect/userinfo";

    private static readonly object DecisionItemKey = new();
    private static readonly object RestSubjectItemKey = new();
    private static readonly object HasCredentialsItemKey = new();
    private static readonly PathString ApiPrefix = "/v1";
    private static readonly MetadataName<RateLimitDecision> DecisionMetadataName = MetadataName.Create<RateLimitDecision>("RateLimitDecision");
    private static readonly ReadOnlyMemory<byte> OAuthRateLimitJsonBytes =
        Encoding.UTF8.GetBytes("{\"error\":\"temporarily_unavailable\",\"error_description\":\"Rate limit exceeded. Retry later.\"}");

    public static IServiceCollection AddApiRateLimiting(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.TryAddSingleton(TimeProvider.System);
        services.AddOptions<RateLimitOptions>()
            .Bind(configuration.GetSection(SectionName))
            .Validate(
                static options => !options.Enabled || (
                    options.WindowSeconds > 0 &&
                    options.RestPermitLimit > 0 &&
                    options.NavigationPermitLimit > 0 &&
                    options.UnauthenticatedClientPermitLimit > 0 &&
                    options.AuthenticatedClientPermitLimit > 0 &&
                    options.UserInfoPermitLimit > 0 &&
                    options.MaxBuckets > 0),
                "RateLimits values must all be positive integers when RateLimits:Enabled is true.")
            .ValidateOnStart();

        services.AddSingleton<QuotaStore>();
        services.AddSingleton<PartitionedRateLimiter<HttpContext>, ApiGlobalRateLimiter>();
        services.AddOptions<RateLimiterOptions>()
            .Configure<PartitionedRateLimiter<HttpContext>>(static (options, globalLimiter) =>
            {
                options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
                options.GlobalLimiter = globalLimiter;
                options.OnRejected = OnRejectedAsync;
            });
        services.AddRateLimiter();

        return services;
    }

    public static WebApplication UseApiRateLimiting(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.Use(static async (context, next) =>
        {
            var options = context.RequestServices.GetRequiredService<IOptions<RateLimitOptions>>().Value;
            if (options.Enabled)
            {
                await PrepareRateLimitContextAsync(context).ConfigureAwait(false);
            }

            await next(context).ConfigureAwait(false);
        });
        app.UseRateLimiter();

        return app;
    }

    public static OpenIddictServerBuilder ConfigureOAuthRateLimiting(this OpenIddictServerBuilder server)
    {
        ArgumentNullException.ThrowIfNull(server);

        server.AddEventHandler<OpenIddictServerEvents.ValidateTokenRequestContext>(builder =>
            builder.UseInlineHandler(static context =>
                HandleClientAuthenticatedAsync(context.Transaction.GetHttpRequest()?.HttpContext, context.ClientId, context))
                .SetOrder(OpenIddictServerHandlers.Exchange.ValidateAuthentication.Descriptor.Order + 1));

        server.AddEventHandler<OpenIddictServerEvents.ValidateRevocationRequestContext>(builder =>
            builder.UseInlineHandler(static context =>
                HandleClientAuthenticatedAsync(context.Transaction.GetHttpRequest()?.HttpContext, context.ClientId, context))
                .SetOrder(OpenIddictServerHandlers.Revocation.ValidateAuthentication.Descriptor.Order + 1));

        server.AddEventHandler<OpenIddictServerEvents.ValidateUserInfoRequestContext>(builder =>
            builder.UseInlineHandler(static context =>
                HandleUserInfoAuthenticatedAsync(context))
                .SetOrder(OpenIddictServerHandlers.UserInfo.ValidateAuthentication.Descriptor.Order + 1));

        server.AddEventHandler<OpenIddictServerEvents.ApplyTokenResponseContext>(builder =>
            builder.UseInlineHandler(static async context =>
            {
                if (await HandleOAuthResponseAsync(context.Transaction.GetHttpRequest()?.HttpContext).ConfigureAwait(false))
                {
                    context.HandleRequest();
                }
            }).SetOrder(OpenIddictServerAspNetCoreHandlers.AttachHttpResponseCode<OpenIddictServerEvents.ApplyTokenResponseContext>.Descriptor.Order - 1));

        server.AddEventHandler<OpenIddictServerEvents.ApplyRevocationResponseContext>(builder =>
            builder.UseInlineHandler(static async context =>
            {
                if (await HandleOAuthResponseAsync(context.Transaction.GetHttpRequest()?.HttpContext).ConfigureAwait(false))
                {
                    context.HandleRequest();
                }
            }).SetOrder(OpenIddictServerAspNetCoreHandlers.AttachHttpResponseCode<OpenIddictServerEvents.ApplyRevocationResponseContext>.Descriptor.Order - 1));

        server.AddEventHandler<OpenIddictServerEvents.ApplyUserInfoResponseContext>(builder =>
            builder.UseInlineHandler(static async context =>
            {
                if (await HandleOAuthResponseAsync(context.Transaction.GetHttpRequest()?.HttpContext).ConfigureAwait(false))
                {
                    context.HandleRequest();
                }
            }).SetOrder(OpenIddictServerAspNetCoreHandlers.AttachHttpResponseCode<OpenIddictServerEvents.ApplyUserInfoResponseContext>.Descriptor.Order - 1));

        return server;
    }

    internal static string NormalizeClientIpKey(IPAddress? address)
    {
        if (address is null)
        {
            return "unknown";
        }

        if (address.IsIPv4MappedToIPv6)
        {
            return address.MapToIPv4().ToString();
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            Span<byte> bytes = stackalloc byte[16];
            if (address.TryWriteBytes(bytes, out var written) && written == 16)
            {
                bytes[8..].Clear();
                return string.Create(CultureInfo.InvariantCulture, $"{new IPAddress(bytes)}/64");
            }
        }

        return address.ToString();
    }

    internal static RouteKind ClassifyRoute(PathString path)
    {
        if (MatchesSegment(path, HealthEndpoints.LivenessPath) ||
            MatchesSegment(path, HealthEndpoints.AlivePath) ||
            MatchesSegment(path, HealthEndpoints.ReadinessPath))
        {
            return RouteKind.Exempt;
        }

        if (MatchesSegment(path, AuthorizationEndpoints.AuthorizePath) ||
            MatchesSegment(path, AuthorizationEndpoints.GitHubCallbackPath) ||
            MatchesSegment(path, AuthorizationEndpoints.EndSessionPath))
        {
            return RouteKind.Navigation;
        }

        if (MatchesSegment(path, TokenPath) || MatchesSegment(path, RevocationPath))
        {
            return RouteKind.TokenOrRevocation;
        }

        if (MatchesSegment(path, UserInfoPath))
        {
            return RouteKind.UserInfo;
        }

        return path.StartsWithSegments(ApiPrefix, StringComparison.OrdinalIgnoreCase)
            ? RouteKind.Rest
            : RouteKind.Exempt;
    }

    private static bool MatchesSegment(PathString path, string target) =>
        path.StartsWithSegments(target, StringComparison.OrdinalIgnoreCase, out var remaining) &&
        (remaining == PathString.Empty || string.Equals(remaining.Value, "/", StringComparison.Ordinal));

    private static async ValueTask PrepareRateLimitContextAsync(HttpContext context)
    {
        var routeKind = ClassifyRoute(context.Request.Path);
        switch (routeKind)
        {
            case RouteKind.TokenOrRevocation:
                context.Items[HasCredentialsItemKey] = await HasClientCredentialsAsync(context.Request, context.RequestAborted).ConfigureAwait(false);
                break;

            case RouteKind.UserInfo:
                context.Items[HasCredentialsItemKey] = await HasUserInfoCredentialsAsync(context.Request, context.RequestAborted).ConfigureAwait(false);
                break;

            case RouteKind.Rest when TryGetBearerToken(context.Request, out var bearerToken):
                var validationService = context.RequestServices.GetService<OpenIddictValidationService>();
                if (validationService is not null)
                {
                    try
                    {
                        var principal = await validationService.ValidateAccessTokenAsync(bearerToken, context.RequestAborted)
                            .ConfigureAwait(false);
                        var subject = principal.GetClaim(Claims.Subject);
                        if (!string.IsNullOrWhiteSpace(subject))
                        {
                            context.Items[RestSubjectItemKey] = subject;
                        }
                    }
                    catch (Exception ex) when (ex is OpenIddictExceptions.ProtocolException or OpenIddictExceptions.ValidationException or SecurityTokenException)
                    {
                        context.Items.Remove(RestSubjectItemKey);
                    }
                }
                break;
        }
    }

    private static bool TryGetBearerToken(HttpRequest request, out string token)
    {
        var headers = request.Headers.Authorization;
        for (var i = 0; i < headers.Count; i++)
        {
            var value = headers[i];
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            var span = value.AsSpan().Trim();
            if (span.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                var candidate = span["Bearer ".Length..].Trim();
                if (!candidate.IsEmpty)
                {
                    token = candidate.ToString();
                    return true;
                }
            }
        }

        token = string.Empty;
        return false;
    }

    private static bool HasAuthorizationScheme(HttpRequest request, string prefix)
    {
        var headers = request.Headers.Authorization;
        for (var i = 0; i < headers.Count; i++)
        {
            var value = headers[i];
            if (!string.IsNullOrWhiteSpace(value) &&
                value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                value.Trim().Length > prefix.Length - 1)
            {
                return true;
            }
        }

        return false;
    }

    private static async ValueTask<bool> HasClientCredentialsAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (HasAuthorizationScheme(request, "Basic "))
        {
            return true;
        }

        if (!HttpMethods.IsPost(request.Method) || !request.HasFormContentType)
        {
            return false;
        }

        try
        {
            var form = await request.ReadFormAsync(cancellationToken).ConfigureAwait(false);
            return !string.IsNullOrWhiteSpace(form["client_secret"]);
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or BadHttpRequestException)
        {
            return false;
        }
    }

    private static async ValueTask<bool> HasUserInfoCredentialsAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (HasAuthorizationScheme(request, "Bearer "))
        {
            return true;
        }

        if (HttpMethods.IsGet(request.Method) && !string.IsNullOrWhiteSpace(request.Query["access_token"]))
        {
            return true;
        }

        if (!HttpMethods.IsPost(request.Method) || !request.HasFormContentType)
        {
            return false;
        }

        try
        {
            var form = await request.ReadFormAsync(cancellationToken).ConfigureAwait(false);
            return !string.IsNullOrWhiteSpace(form["access_token"]);
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or BadHttpRequestException)
        {
            return false;
        }
    }

    private static ValueTask HandleClientAuthenticatedAsync<TContext>(
        HttpContext? httpContext,
        string? clientId,
        TContext context)
        where TContext : OpenIddictServerEvents.BaseValidatingContext
    {
        if (httpContext is null || string.IsNullOrWhiteSpace(clientId))
        {
            return ValueTask.CompletedTask;
        }

        var options = httpContext.RequestServices.GetRequiredService<IOptions<RateLimitOptions>>().Value;
        if (!options.Enabled)
        {
            return ValueTask.CompletedTask;
        }

        var store = httpContext.RequestServices.GetRequiredService<QuotaStore>();
        var decision = store.Acquire(
            AuthenticatedClientPolicyName,
            "client:" + clientId,
            options.AuthenticatedClientPermitLimit,
            options.WindowSeconds);
        httpContext.Items[DecisionItemKey] = decision;
        ApplyRateLimitHeaders(httpContext.Response, decision);

        if (!decision.IsAcquired)
        {
            context.Reject(
                error: Errors.TemporarilyUnavailable,
                description: "Rate limit exceeded. Retry later.");
        }

        return ValueTask.CompletedTask;
    }

    private static ValueTask HandleUserInfoAuthenticatedAsync(OpenIddictServerEvents.ValidateUserInfoRequestContext context)
    {
        var httpContext = context.Transaction.GetHttpRequest()?.HttpContext;
        var subject = context.AccessTokenPrincipal?.GetClaim(Claims.Subject);
        if (httpContext is null || string.IsNullOrWhiteSpace(subject))
        {
            return ValueTask.CompletedTask;
        }

        var options = httpContext.RequestServices.GetRequiredService<IOptions<RateLimitOptions>>().Value;
        if (!options.Enabled)
        {
            return ValueTask.CompletedTask;
        }

        var store = httpContext.RequestServices.GetRequiredService<QuotaStore>();
        var decision = store.Acquire(
            UserInfoPolicyName,
            "sub:" + subject,
            options.UserInfoPermitLimit,
            options.WindowSeconds);
        httpContext.Items[DecisionItemKey] = decision;
        ApplyRateLimitHeaders(httpContext.Response, decision);

        if (!decision.IsAcquired)
        {
            context.Reject(
                error: Errors.TemporarilyUnavailable,
                description: "Rate limit exceeded. Retry later.");
        }

        return ValueTask.CompletedTask;
    }

    private static async ValueTask<bool> HandleOAuthResponseAsync(HttpContext? httpContext)
    {
        if (httpContext is null)
        {
            return false;
        }

        var options = httpContext.RequestServices.GetRequiredService<IOptions<RateLimitOptions>>().Value;
        if (!options.Enabled)
        {
            return false;
        }

        RateLimitDecision decision;
        if (httpContext.Items.TryGetValue(DecisionItemKey, out var obj) && obj is RateLimitDecision existing)
        {
            decision = existing;
        }
        else
        {
            var store = httpContext.RequestServices.GetRequiredService<QuotaStore>();
            var ipKey = "ip:" + NormalizeClientIpKey(httpContext.Connection.RemoteIpAddress);
            decision = store.Acquire(
                UnauthenticatedClientPolicyName,
                ipKey,
                options.UnauthenticatedClientPermitLimit,
                options.WindowSeconds);
            httpContext.Items[DecisionItemKey] = decision;
        }

        ApplyRateLimitHeaders(httpContext.Response, decision);
        if (decision.IsAcquired)
        {
            return false;
        }

        await WriteOAuthTooManyRequestsAsync(httpContext, decision, httpContext.RequestAborted).ConfigureAwait(false);
        return true;
    }

    private static async ValueTask OnRejectedAsync(OnRejectedContext context, CancellationToken cancellationToken)
    {
        var httpContext = context.HttpContext;
        if (httpContext.Response.HasStarted)
        {
            return;
        }

        RateLimitDecision decision;
        if (!context.Lease.TryGetMetadata(DecisionMetadataName, out decision))
        {
            if (httpContext.Items.TryGetValue(DecisionItemKey, out var obj) && obj is RateLimitDecision fromItems)
            {
                decision = fromItems;
            }
            else
            {
                return;
            }
        }

        var routeKind = ClassifyRoute(httpContext.Request.Path);
        if (routeKind is RouteKind.TokenOrRevocation or RouteKind.UserInfo)
        {
            await WriteOAuthTooManyRequestsAsync(httpContext, decision, cancellationToken).ConfigureAwait(false);
            return;
        }

        httpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        httpContext.Response.Headers.RetryAfter = decision.ResetSeconds.ToString(CultureInfo.InvariantCulture);
        httpContext.Response.Headers.CacheControl = "no-store";
        ApplyRateLimitHeaders(httpContext.Response, decision);

        var problem = TypedResults.Problem(
            detail: "Rate limit exceeded. Retry after the duration specified in the Retry-After header.",
            statusCode: StatusCodes.Status429TooManyRequests,
            title: "Too many requests",
            type: Problems.DefaultType);
        await problem.ExecuteAsync(httpContext).ConfigureAwait(false);
    }

    private static async ValueTask WriteOAuthTooManyRequestsAsync(
        HttpContext httpContext,
        RateLimitDecision decision,
        CancellationToken cancellationToken)
    {
        if (httpContext.Response.HasStarted)
        {
            return;
        }

        httpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        httpContext.Response.Headers.RetryAfter = decision.ResetSeconds.ToString(CultureInfo.InvariantCulture);
        httpContext.Response.Headers.CacheControl = "no-store";
        ApplyRateLimitHeaders(httpContext.Response, decision);
        httpContext.Response.ContentType = "application/json; charset=utf-8";
        await httpContext.Response.BodyWriter.WriteAsync(OAuthRateLimitJsonBytes, cancellationToken).ConfigureAwait(false);
    }

    private static void ApplyRateLimitHeaders(HttpResponse response, RateLimitDecision decision)
    {
        response.Headers["RateLimit-Policy"] = string.Create(
            CultureInfo.InvariantCulture,
            $"\"{decision.PolicyName}\";q={decision.Limit};w={decision.WindowSeconds}");
        response.Headers["RateLimit"] = string.Create(
            CultureInfo.InvariantCulture,
            $"\"{decision.PolicyName}\";r={decision.Remaining};t={decision.ResetSeconds}");
    }

    internal sealed class RateLimitOptions
    {
        public bool Enabled { get; set; } = true;

        public int WindowSeconds { get; set; } = 60;

        public int RestPermitLimit { get; set; } = 120;

        public int NavigationPermitLimit { get; set; } = 20;

        public int UnauthenticatedClientPermitLimit { get; set; } = 30;

        public int AuthenticatedClientPermitLimit { get; set; } = 600;

        public int UserInfoPermitLimit { get; set; } = 120;

        public int MaxBuckets { get; set; } = 16_384;
    }

    internal enum RouteKind
    {
        Exempt = 0,
        Rest = 1,
        Navigation = 2,
        TokenOrRevocation = 3,
        UserInfo = 4,
    }

    internal readonly record struct RateLimitDecision(
        string PolicyName,
        int Limit,
        int WindowSeconds,
        int Remaining,
        int ResetSeconds,
        bool IsAcquired);

    private sealed class QuotaStore(TimeProvider timeProvider, IOptions<RateLimitOptions> optionsAccessor)
    {
        private const int DefaultEvictionThreshold = 4096;
        private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(30);

        private readonly ConcurrentDictionary<string, FixedWindowCounter> _buckets = new(StringComparer.Ordinal);
        private long _lastSweepTicks = timeProvider.GetUtcNow().UtcTicks;
        private int _sweepInProgress;

        public RateLimitDecision Acquire(string policyName, string partitionKey, int permitLimit, int windowSeconds)
        {
            var compositeKey = string.Concat(policyName, "\0", partitionKey);
            var now = timeProvider.GetUtcNow();
            var window = TimeSpan.FromSeconds(windowSeconds);

            MaybeEvict(now);

            for (var attempt = 0; attempt < 8; attempt++)
            {
                var bucket = _buckets.GetOrAdd(compositeKey, static (_, endsAt) => new FixedWindowCounter(endsAt), now + window);
                if (bucket.TryAcquire(now, window, policyName, permitLimit, windowSeconds, out var decision))
                {
                    return decision;
                }

                _buckets.TryRemove(KeyValuePair.Create(compositeKey, bucket));
            }

            var fallback = new FixedWindowCounter(now + window);
            fallback.TryAcquire(now, window, policyName, permitLimit, windowSeconds, out var fallbackDecision);
            _buckets.TryAdd(compositeKey, fallback);
            return fallbackDecision;
        }

        private void MaybeEvict(DateTimeOffset now)
        {
            var maxBuckets = Math.Max(1, optionsAccessor.Value.MaxBuckets);
            var evictionThreshold = Math.Min(DefaultEvictionThreshold, maxBuckets);
            var currentCount = _buckets.Count;
            if (currentCount < evictionThreshold)
            {
                return;
            }

            var atCap = currentCount >= maxBuckets;
            var lastSweep = Interlocked.Read(ref _lastSweepTicks);
            if (!atCap && now.UtcTicks - lastSweep < SweepInterval.Ticks)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _sweepInProgress, 1, 0) != 0)
            {
                return;
            }

            try
            {
                Interlocked.Exchange(ref _lastSweepTicks, now.UtcTicks);
                EvictExpired(now);
                TrimExcessBuckets(maxBuckets);
            }
            finally
            {
                Interlocked.Exchange(ref _sweepInProgress, 0);
            }
        }

        private void EvictExpired(DateTimeOffset now)
        {
            foreach (var entry in _buckets)
            {
                if (entry.Value.TryMarkEvictedIfExpired(now))
                {
                    _buckets.TryRemove(KeyValuePair.Create(entry.Key, entry.Value));
                }
            }
        }

        private void TrimExcessBuckets(int maxBuckets)
        {
            var currentCount = _buckets.Count;
            if (currentCount < maxBuckets)
            {
                return;
            }

            var targetRemaining = maxBuckets <= 1 ? 0 : Math.Min(maxBuckets - 1, (maxBuckets * 3) / 4);
            var toEvict = currentCount - targetRemaining;
            if (toEvict <= 0)
            {
                return;
            }

            var candidates = new List<(string Key, FixedWindowCounter Counter, int Count, long WindowEndsAtTicks)>(currentCount);
            foreach (var entry in _buckets)
            {
                var (count, windowEndsAtTicks) = entry.Value.GetEvictionSnapshot();
                candidates.Add((entry.Key, entry.Value, count, windowEndsAtTicks));
            }

            candidates.Sort(static (left, right) =>
            {
                var countCompare = left.Count.CompareTo(right.Count);
                return countCompare != 0 ? countCompare : left.WindowEndsAtTicks.CompareTo(right.WindowEndsAtTicks);
            });

            var removed = 0;
            foreach (var candidate in candidates)
            {
                if (removed >= toEvict)
                {
                    break;
                }

                if (candidate.Counter.TryMarkEvicted())
                {
                    _buckets.TryRemove(KeyValuePair.Create(candidate.Key, candidate.Counter));
                    removed++;
                }
            }
        }

        private sealed class FixedWindowCounter(DateTimeOffset initialWindowEndsAt)
        {
            private readonly Lock _gate = new();
            private DateTimeOffset _windowEndsAt = initialWindowEndsAt;
            private int _count;
            private bool _evicted;

            public bool TryAcquire(
                DateTimeOffset now,
                TimeSpan window,
                string policyName,
                int permitLimit,
                int windowSeconds,
                out RateLimitDecision decision)
            {
                lock (_gate)
                {
                    if (_evicted)
                    {
                        decision = default;
                        return false;
                    }

                    if (now >= _windowEndsAt)
                    {
                        _count = 0;
                        _windowEndsAt = now + window;
                    }

                    var resetSeconds = Math.Clamp(
                        (int)Math.Ceiling((_windowEndsAt - now).TotalSeconds),
                        1,
                        windowSeconds);

                    if (_count < permitLimit)
                    {
                        _count++;
                        var remaining = permitLimit - _count;
                        decision = new RateLimitDecision(policyName, permitLimit, windowSeconds, remaining, resetSeconds, true);
                        return true;
                    }

                    decision = new RateLimitDecision(policyName, permitLimit, windowSeconds, 0, resetSeconds, false);
                    return true;
                }
            }

            public bool TryMarkEvictedIfExpired(DateTimeOffset now)
            {
                lock (_gate)
                {
                    if (_evicted || _windowEndsAt > now)
                    {
                        return false;
                    }

                    _evicted = true;
                    return true;
                }
            }

            public bool TryMarkEvicted()
            {
                lock (_gate)
                {
                    if (_evicted)
                    {
                        return false;
                    }

                    _evicted = true;
                    return true;
                }
            }

            public (int Count, long WindowEndsAtTicks) GetEvictionSnapshot()
            {
                lock (_gate)
                {
                    return (_count, _windowEndsAt.UtcTicks);
                }
            }
        }
    }

    private sealed class ApiGlobalRateLimiter(
        QuotaStore store,
        IOptions<RateLimitOptions> optionsAccessor) : PartitionedRateLimiter<HttpContext>
    {
        public override RateLimiterStatistics? GetStatistics(HttpContext resource) => null;

        protected override RateLimitLease AttemptAcquireCore(HttpContext resource, int permitCount)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(permitCount);

            var options = optionsAccessor.Value;
            if (!options.Enabled)
            {
                return NoLimitLease.Instance;
            }

            var routeKind = ClassifyRoute(resource.Request.Path);
            if (routeKind == RouteKind.Exempt)
            {
                return NoLimitLease.Instance;
            }

            if (routeKind is RouteKind.TokenOrRevocation or RouteKind.UserInfo &&
                resource.Items.TryGetValue(HasCredentialsItemKey, out var hasCredsObj) &&
                hasCredsObj is true)
            {
                return NoLimitLease.Instance;
            }

            var decision = routeKind switch
            {
                RouteKind.Navigation => store.Acquire(
                    NavigationPolicyName,
                    "ip:" + NormalizeClientIpKey(resource.Connection.RemoteIpAddress),
                    options.NavigationPermitLimit,
                    options.WindowSeconds),
                RouteKind.TokenOrRevocation or RouteKind.UserInfo => store.Acquire(
                    UnauthenticatedClientPolicyName,
                    "ip:" + NormalizeClientIpKey(resource.Connection.RemoteIpAddress),
                    options.UnauthenticatedClientPermitLimit,
                    options.WindowSeconds),
                _ => store.Acquire(
                    RestPolicyName,
                    resource.Items.TryGetValue(RestSubjectItemKey, out var subObj) && subObj is string sub && !string.IsNullOrWhiteSpace(sub)
                        ? "sub:" + sub
                        : "ip:" + NormalizeClientIpKey(resource.Connection.RemoteIpAddress),
                    options.RestPermitLimit,
                    options.WindowSeconds),
            };

            resource.Items[DecisionItemKey] = decision;
            if (decision.IsAcquired)
            {
                ApplyRateLimitHeaders(resource.Response, decision);
            }

            return new FixedWindowRateLimitLease(decision);
        }

        protected override ValueTask<RateLimitLease> AcquireAsyncCore(
            HttpContext resource,
            int permitCount,
            CancellationToken cancellationToken) =>
            new(AttemptAcquireCore(resource, permitCount));
    }

    private sealed class FixedWindowRateLimitLease(RateLimitDecision decision) : RateLimitLease
    {
        private static readonly string[] AcquiredMetadataNames = [DecisionMetadataName.Name];
        private static readonly string[] RejectedMetadataNames = [DecisionMetadataName.Name, MetadataName.RetryAfter.Name];

        public override bool IsAcquired => decision.IsAcquired;

        public override IEnumerable<string> MetadataNames =>
            decision.IsAcquired ? AcquiredMetadataNames : RejectedMetadataNames;

        public override bool TryGetMetadata(string metadataName, out object? metadata)
        {
            if (string.Equals(metadataName, DecisionMetadataName.Name, StringComparison.Ordinal))
            {
                metadata = decision;
                return true;
            }

            if (!decision.IsAcquired && string.Equals(metadataName, MetadataName.RetryAfter.Name, StringComparison.Ordinal))
            {
                metadata = TimeSpan.FromSeconds(decision.ResetSeconds);
                return true;
            }

            metadata = null;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
        }
    }

    private sealed class NoLimitLease : RateLimitLease
    {
        public static NoLimitLease Instance { get; } = new();

        public override bool IsAcquired => true;

        public override IEnumerable<string> MetadataNames => [];

        public override bool TryGetMetadata(string metadataName, out object? metadata)
        {
            metadata = null;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
        }
    }
}
