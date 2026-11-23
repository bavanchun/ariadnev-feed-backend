namespace AriadnevFeed.Application.Ingestion;

public sealed record SyncConfiguredSources(IReadOnlyList<ConfiguredSource> Sources) : ICommand;
