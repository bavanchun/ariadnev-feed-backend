namespace AriadnevFeed.Application.Ingestion;

public sealed record RecordFetchFailure(
    Guid SourceId,
    FetchFailureKind FailureKind,
    DateTimeOffset FetchedAt) : ICommand;
