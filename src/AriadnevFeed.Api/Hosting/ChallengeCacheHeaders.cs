namespace AriadnevFeed.Api.Hosting;

internal static class ChallengeCacheHeaders
{
    private static readonly PathString ApiPrefix = "/v1";

    public static WebApplication UseChallengeCacheHeaders(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.Use(static (context, next) =>
        {
            context.Response.OnStarting(static state =>
            {
                var httpContext = (HttpContext)state;
                if (httpContext.Request.Path.StartsWithSegments(ApiPrefix, StringComparison.OrdinalIgnoreCase) &&
                    httpContext.Response.StatusCode is StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden)
                {
                    var existing = httpContext.Response.Headers.CacheControl.ToString();
                    if (!existing.Contains("no-store", StringComparison.OrdinalIgnoreCase))
                    {
                        httpContext.Response.Headers.CacheControl = "no-store";
                    }
                }

                return Task.CompletedTask;
            }, context);

            return next(context);
        });

        return app;
    }
}
