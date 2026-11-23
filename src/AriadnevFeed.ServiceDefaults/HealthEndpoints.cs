using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace AriadnevFeed.ServiceDefaults;

public static class HealthEndpoints
{
    public const string LiveTag = "live";
    public const string ReadyTag = "ready";
    public const string LivenessPath = "/v1/health";
    public const string AlivePath = "/v1/alive";
    public const string ReadinessPath = "/v1/health/ready";

    internal static bool IsLiveCheck(HealthCheckRegistration registration) =>
        registration.Tags.Contains(LiveTag, StringComparer.Ordinal);

    internal static bool IsReadyCheck(HealthCheckRegistration registration) =>
        registration.Tags.Contains(ReadyTag, StringComparer.Ordinal);

    internal static async Task WriteReadinessResponseAsync(HttpContext context, HealthReport report)
    {
        context.Response.Headers.CacheControl = "no-store, no-cache";
        context.Response.Headers.Pragma = "no-cache";
        context.Response.Headers.Expires = "Thu, 01 Jan 1970 00:00:00 GMT";
        context.Response.StatusCode = report.Status == HealthStatus.Unhealthy
            ? StatusCodes.Status503ServiceUnavailable
            : StatusCodes.Status200OK;
        context.Response.ContentType = "application/json; charset=utf-8";

        if (HttpMethods.IsHead(context.Request.Method))
        {
            return;
        }

        using (var writer = new Utf8JsonWriter(context.Response.BodyWriter))
        {
            writer.WriteStartObject();
            writer.WriteString("status", report.Status.ToString());
            writer.WriteStartObject("checks");
            foreach (var entry in report.Entries)
            {
                writer.WriteString(entry.Key, entry.Value.Status.ToString());
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.Flush();
        }

        await context.Response.BodyWriter.FlushAsync(context.RequestAborted).ConfigureAwait(false);
    }
}
