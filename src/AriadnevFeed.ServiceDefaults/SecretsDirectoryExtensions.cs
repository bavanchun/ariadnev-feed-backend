using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.KeyPerFile;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace AriadnevFeed.ServiceDefaults;

public static class SecretsDirectoryExtensions
{
    internal const string ConfigurationKey = "SecretsDirectory";
    private const string AddedSourcePropertyKey = "AriadnevFeed.SecretsDirectorySource";

    /// <summary>
    /// Adds a key-per-file configuration source for <c>SecretsDirectory</c> at the end of the configuration pipeline so secret files override earlier sources.
    /// </summary>
    public static void AddSecretsDirectory(this IHostApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var rawPath = builder.Configuration[ConfigurationKey];
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return;
        }

        var fullPath = Path.GetFullPath(rawPath.Trim());
        if (!Directory.Exists(fullPath))
        {
            throw new DirectoryNotFoundException(
                $"Configured {ConfigurationKey} directory '{fullPath}' does not exist.");
        }

        if (builder.Properties.TryGetValue(AddedSourcePropertyKey, out var previous) &&
            previous is KeyPerFileConfigurationSource previousSource)
        {
            builder.Configuration.Sources.Remove(previousSource);
        }

        // PhysicalFileProvider + ReloadOnChange=false avoids inotify watches and keeps container secrets immutable per start.
        var source = new KeyPerFileConfigurationSource
        {
            FileProvider = new PhysicalFileProvider(fullPath),
            Optional = false,
            ReloadOnChange = false,
            SectionDelimiter = "__",
            IgnorePrefix = ".",
        };

        builder.Configuration.Add(source);
        builder.Properties[AddedSourcePropertyKey] = source;
    }
}
