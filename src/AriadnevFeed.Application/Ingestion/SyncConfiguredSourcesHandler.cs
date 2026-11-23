using AriadnevFeed.Domain.Ingestion;
using AriadnevFeed.Domain.Platform;

namespace AriadnevFeed.Application.Ingestion;

public sealed class SyncConfiguredSourcesHandler(IFeedSourceStore sources, TimeProvider clock)
    : ICommandHandler<SyncConfiguredSources>
{
    public async Task HandleAsync(SyncConfiguredSources command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Sources is null)
        {
            throw new ArgumentException("Configured source list cannot be null.", nameof(command));
        }

        var now = clock.GetUtcNow();
        var existing = await sources.ListAllAsync(cancellationToken).ConfigureAwait(false);
        var byKey = existing.ToDictionary(source => source.Key, StringComparer.Ordinal);
        var configuredKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var configured in command.Sources)
        {
            if (!configuredKeys.Add(configured.Key))
            {
                throw new InvalidOperationException($"Duplicate feed source key '{configured.Key}' in configuration.");
            }

            await UpsertSourceAsync(byKey, configured, now, cancellationToken).ConfigureAwait(false);
        }

        foreach (var current in existing)
        {
            if (!configuredKeys.Contains(current.Key) && current.Enabled)
            {
                current.Disable();
                await sources.SaveAsync(current, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private Task UpsertSourceAsync(
        Dictionary<string, FeedSource> byKey,
        ConfiguredSource configured,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (byKey.TryGetValue(configured.Key, out var current))
        {
            current.ApplyConfiguration(
                configured.Name,
                configured.FeedUrl,
                configured.SiteUrl,
                configured.Language,
                configured.PollInterval,
                configured.Enabled,
                configured.ExcerptPermitted,
                configured.ExcerptMaxLength,
                now);
            return sources.SaveAsync(current, cancellationToken);
        }

        var created = FeedSource.Create(
            MessageId.Create(now),
            configured.Key,
            configured.Name,
            configured.FeedUrl,
            configured.SiteUrl,
            configured.Language,
            configured.PollInterval,
            now,
            configured.Enabled,
            configured.ExcerptPermitted,
            configured.ExcerptMaxLength);
        return sources.SaveAsync(created, cancellationToken);
    }
}
