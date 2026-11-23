namespace AriadnevFeed.Application.Ingestion;

public sealed class FeedFetchResult : IDisposable, IAsyncDisposable
{
    private FeedFetchResult(
        FeedFetchOutcome outcome,
        Stream? body,
        string? etag,
        DateTimeOffset? lastModified,
        FetchFailureKind? failureKind)
    {
        Outcome = outcome;
        Body = body;
        ETag = etag;
        LastModified = lastModified;
        FailureKind = failureKind;
    }

    public FeedFetchOutcome Outcome { get; }
    public Stream? Body { get; }
    public string? ETag { get; }
    public DateTimeOffset? LastModified { get; }
    public FetchFailureKind? FailureKind { get; }

    public static FeedFetchResult Updated(Stream body, string? etag, DateTimeOffset? lastModified)
    {
        ArgumentNullException.ThrowIfNull(body);
        return new FeedFetchResult(FeedFetchOutcome.Updated, body, etag, lastModified, failureKind: null);
    }

    public static FeedFetchResult NotModified(string? etag, DateTimeOffset? lastModified) =>
        new(FeedFetchOutcome.NotModified, body: null, etag, lastModified, failureKind: null);

    public static FeedFetchResult Failed(FetchFailureKind failureKind) =>
        new(FeedFetchOutcome.Failed, body: null, etag: null, lastModified: null, failureKind);

    public void Dispose() => Body?.Dispose();

    public ValueTask DisposeAsync() => Body is null ? ValueTask.CompletedTask : Body.DisposeAsync();
}
