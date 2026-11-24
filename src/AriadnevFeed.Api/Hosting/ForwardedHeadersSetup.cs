using Microsoft.AspNetCore.HttpOverrides;
using IPNetwork = System.Net.IPNetwork;

namespace AriadnevFeed.Api.Hosting;

internal static class ForwardedHeadersSetup
{
    internal const string SectionKey = "Hosting:TrustedProxyNetworks";

    public static ForwardedHeadersOptions? BuildOptions(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var section = configuration.GetSection(SectionKey);
        if (!string.IsNullOrWhiteSpace(section.Value))
        {
            throw new InvalidOperationException(
                $"Configuration section '{SectionKey}' must be configured as an indexed array (for example '{SectionKey}:0'), not a scalar value.");
        }

        var configured = section.Get<string[]?>();
        if (configured is null || configured.Length == 0)
        {
            return null;
        }

        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
            ForwardLimit = 1,
        };
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();

        foreach (var rawEntry in configured)
        {
            if (string.IsNullOrWhiteSpace(rawEntry))
            {
                throw new InvalidOperationException(
                    $"Configuration section '{SectionKey}' must not contain empty entries.");
            }

            var trimmed = rawEntry.Trim();
            if (!trimmed.Contains('/', StringComparison.Ordinal) ||
                !IPNetwork.TryParse(trimmed, out var network))
            {
                throw new InvalidOperationException(
                    $"Invalid CIDR entry '{rawEntry}' in configuration section '{SectionKey}'. Expected an IPv4 or IPv6 network in CIDR notation.");
            }

            options.KnownIPNetworks.Add(network);
        }

        return options;
    }

    public static WebApplication UseConfiguredForwardedHeaders(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var options = BuildOptions(app.Configuration);
        if (options is not null)
        {
            app.UseForwardedHeaders(options);
        }

        return app;
    }
}
