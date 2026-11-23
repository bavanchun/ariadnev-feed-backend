using System.Diagnostics;
using System.Text;

namespace AriadnevFeed.Infrastructure.Platform;

internal static class TraceContext
{
    public const string TraceParentHeader = "traceparent";
    public const string TraceStateHeader = "tracestate";
    private const string DeathHeader = "x-death";
    private const string FirstDeathHeaderPrefix = "x-first-death-";
    private const string LastDeathHeaderPrefix = "x-last-death-";
    private const string PublishSequenceHeader = "x-publish-seqno";

    public static (string? TraceParent, string? TraceState) CaptureCurrent()
    {
        var current = Activity.Current;
        if (current is null)
        {
            return (null, null);
        }

        var traceParent = FormatTraceParent(current.Context);
        var traceState = string.IsNullOrEmpty(current.TraceStateString) ? null : current.TraceStateString;
        return (traceParent, traceState);
    }

    public static string FormatTraceParent(ActivityContext context)
    {
        var flags = (byte)context.TraceFlags;
        return FormattableString.Invariant($"00-{context.TraceId}-{context.SpanId}-{flags:x2}");
    }

    public static bool TryParse(string? traceParent, string? traceState, out ActivityContext context)
    {
        if (string.IsNullOrWhiteSpace(traceParent))
        {
            context = default;
            return false;
        }

        return ActivityContext.TryParse(traceParent, traceState, isRemote: true, out context);
    }

    public static void Inject(Activity? activity, ActivityContext fallbackContext, IDictionary<string, object?> headers)
    {
        var context = activity?.Context ?? fallbackContext;
        if (context == default)
        {
            return;
        }

        headers[TraceParentHeader] = FormatTraceParent(context);
        if (!string.IsNullOrEmpty(context.TraceState))
        {
            headers[TraceStateHeader] = context.TraceState;
        }
    }

    public static ActivityContext Extract(IDictionary<string, object?>? headers)
    {
        if (headers is null)
        {
            return default;
        }

        var traceParent = ReadHeaderString(headers, TraceParentHeader);
        if (string.IsNullOrWhiteSpace(traceParent))
        {
            return default;
        }

        var traceState = ReadHeaderString(headers, TraceStateHeader);
        return TryParse(traceParent, traceState, out var context) ? context : default;
    }

    public static Dictionary<string, object?> CopyApplicationAndTraceHeaders(IDictionary<string, object?>? source)
    {
        var copy = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (source is null)
        {
            return copy;
        }

        foreach (var entry in source)
        {
            if (IsBrokerTransientHeader(entry.Key))
            {
                continue;
            }

            copy[entry.Key] = entry.Value;
        }

        return copy;
    }

    private static bool IsBrokerTransientHeader(string key) =>
        string.Equals(key, DeathHeader, StringComparison.OrdinalIgnoreCase) ||
        key.StartsWith(FirstDeathHeaderPrefix, StringComparison.OrdinalIgnoreCase) ||
        key.StartsWith(LastDeathHeaderPrefix, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(key, PublishSequenceHeader, StringComparison.OrdinalIgnoreCase);

    private static string? ReadHeaderString(IDictionary<string, object?> headers, string name)
    {
        if (!headers.TryGetValue(name, out var raw) || raw is null)
        {
            return null;
        }

        return raw switch
        {
            string text => text,
            byte[] bytes => Encoding.UTF8.GetString(bytes),
            ReadOnlyMemory<byte> memory => Encoding.UTF8.GetString(memory.Span),
            _ => null,
        };
    }
}
