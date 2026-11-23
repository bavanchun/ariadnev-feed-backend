using AriadnevFeed.Domain.Feed;
using Xunit;

namespace AriadnevFeed.Domain.Tests.Feed;

public sealed class FeedItemTests
{
    private static readonly DateTimeOffset ObservedAt = new(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid SourceId = Guid.CreateVersion7(ObservedAt);

    [Fact]
    public void ListedAtUsesPublishedDateWhenKnownAndWithinClockSkew()
    {
        var pastPublished = ObservedAt.AddHours(-3);
        var slightlyFuturePublished = ObservedAt.AddMinutes(59);

        var pastItem = CreateItem(publishedAt: pastPublished);
        var withinSkewItem = CreateItem(publishedAt: slightlyFuturePublished);

        Assert.Equal(pastPublished, pastItem.PublishedAt);
        Assert.Equal(pastPublished, pastItem.ListedAt);
        Assert.Equal(slightlyFuturePublished, withinSkewItem.PublishedAt);
        Assert.Equal(slightlyFuturePublished, withinSkewItem.ListedAt);
    }

    [Fact]
    public void ListedAtFallsBackToObservedAtWhenPublishedDateIsMissingOrTooFarInFuture()
    {
        var missingDate = CreateItem(publishedAt: null);
        var minDate = CreateItem(publishedAt: DateTimeOffset.MinValue);
        var farFutureDate = CreateItem(publishedAt: ObservedAt.AddMinutes(61));

        Assert.Null(missingDate.PublishedAt);
        Assert.Equal(ObservedAt, missingDate.ListedAt);

        Assert.Null(minDate.PublishedAt);
        Assert.Equal(ObservedAt, minDate.ListedAt);

        Assert.Null(farFutureDate.PublishedAt);
        Assert.Equal(ObservedAt, farFutureDate.ListedAt);
    }

    [Fact]
    public void ApplyRevisionIgnoresOlderEqualOrIdenticalHashRevisions()
    {
        var item = CreateItem(publishedAt: ObservedAt.AddHours(-1), contentHash: "hash-v1");

        var older = new FeedItemRevision(
            "Older Title",
            new Uri("https://example.com/older"),
            "Older excerpt",
            "en",
            ObservedAt.AddHours(-2),
            "hash-v0",
            ObservedAt.AddMinutes(-5));

        var equalTimestamp = new FeedItemRevision(
            "Same Time Title",
            new Uri("https://example.com/same-time"),
            "Same time excerpt",
            "en",
            ObservedAt.AddHours(-1),
            "hash-v2",
            ObservedAt);

        var identicalHash = new FeedItemRevision(
            "Changed Title With Same Hash",
            new Uri("https://example.com/same-hash"),
            "Changed excerpt",
            "en",
            ObservedAt.AddMinutes(-30),
            "hash-v1",
            ObservedAt.AddMinutes(10));

        Assert.False(item.ApplyRevision(older, ObservedAt.AddMinutes(1)));
        Assert.False(item.ApplyRevision(equalTimestamp, ObservedAt.AddMinutes(2)));
        Assert.False(item.ApplyRevision(identicalHash, ObservedAt.AddMinutes(11)));

        Assert.Equal("Initial Title", item.Title);
        Assert.Equal("Initial excerpt", item.Excerpt);
        Assert.Equal("hash-v1", item.ContentHash);
        Assert.Equal(ObservedAt, item.ObservedAt);
        Assert.Equal(ObservedAt, item.UpdatedAt);
    }

    [Fact]
    public void ApplyRevisionUpdatesContentOnNewerChangedRevisionWhileKeepingIdAndListedAt()
    {
        var initialPublished = ObservedAt.AddHours(-2);
        var item = CreateItem(publishedAt: initialPublished, contentHash: "hash-v1");
        var originalId = item.Id;
        var originalListedAt = item.ListedAt;
        var originalCreatedAt = item.CreatedAt;

        var revisedObservedAt = ObservedAt.AddMinutes(30);
        var revisedUpdatedAt = ObservedAt.AddMinutes(31);
        var revisedPublishedAt = ObservedAt.AddHours(-1);

        var revision = new FeedItemRevision(
            "Revised Title",
            new Uri("https://example.com/posts/1?revised=1"),
            "Revised excerpt",
            "vi",
            revisedPublishedAt,
            "hash-v2",
            revisedObservedAt);

        var applied = item.ApplyRevision(revision, revisedUpdatedAt);

        Assert.True(applied);
        Assert.Equal(originalId, item.Id);
        Assert.Equal(originalListedAt, item.ListedAt);
        Assert.Equal(originalCreatedAt, item.CreatedAt);
        Assert.Equal("Revised Title", item.Title);
        Assert.Equal(new Uri("https://example.com/posts/1?revised=1"), item.OriginalUrl);
        Assert.Equal("Revised excerpt", item.Excerpt);
        Assert.Equal("vi", item.Language);
        Assert.Equal(revisedPublishedAt, item.PublishedAt);
        Assert.Equal("hash-v2", item.ContentHash);
        Assert.Equal(revisedObservedAt, item.ObservedAt);
        Assert.Equal(revisedUpdatedAt, item.UpdatedAt);
    }

    [Fact]
    public void RejectsInvalidIdentifiersUrlsAndLanguages()
    {
        Assert.Throws<ArgumentException>(() => FeedItem.Create(
            Guid.Empty, SourceId, "ext-1", "Title", new Uri("https://example.com/1"),
            null, "en", ObservedAt, "hash-1", ObservedAt, ObservedAt));

        Assert.Throws<ArgumentException>(() => FeedItem.Create(
            Guid.CreateVersion7(ObservedAt), Guid.Empty, "ext-1", "Title", new Uri("https://example.com/1"),
            null, "en", ObservedAt, "hash-1", ObservedAt, ObservedAt));

        Assert.Throws<ArgumentException>(() => FeedItem.Create(
            Guid.CreateVersion7(ObservedAt), SourceId, "ext-1", "Title", new Uri("ftp://example.com/1"),
            null, "en", ObservedAt, "hash-1", ObservedAt, ObservedAt));

        Assert.Throws<ArgumentException>(() => FeedItem.Create(
            Guid.CreateVersion7(ObservedAt), SourceId, "ext-1", "Title", new Uri("https://example.com/1"),
            null, "fr", ObservedAt, "hash-1", ObservedAt, ObservedAt));
    }

    private static FeedItem CreateItem(DateTimeOffset? publishedAt, string contentHash = "hash-v1") =>
        FeedItem.Create(
            Guid.CreateVersion7(ObservedAt),
            SourceId,
            "ext-1",
            "Initial Title",
            new Uri("https://example.com/posts/1"),
            "Initial excerpt",
            "en",
            publishedAt,
            contentHash,
            ObservedAt,
            ObservedAt);
}
