using System.Security.Cryptography;
using System.Text;
using AriadnevFeed.Domain;
using AriadnevFeed.Domain.Feed;
using AriadnevFeed.Domain.Ingestion;
using Xunit;

namespace AriadnevFeed.Domain.Tests.Ingestion;

public sealed class SourceEntryTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ExternalIdUsesGuidThenLinkThenTitleAndPublishedHash()
    {
        var link = new Uri("https://example.com/posts/1");
        var published = Now.AddHours(-2);

        var fromGuid = SourceEntry.ResolveExternalId("  urn:post:1  ", link, "Title", published);
        var fromLink = SourceEntry.ResolveExternalId("   ", link, "Title", published);
        var fromHash = SourceEntry.ResolveExternalId(null, originalUrl: null, "Title", published);
        var fromHashDifferentTime = SourceEntry.ResolveExternalId(null, originalUrl: null, "Title", published.AddMinutes(1));

        Assert.Equal("urn:post:1", fromGuid);
        Assert.Equal("https://example.com/posts/1", fromLink);
        Assert.Equal(64, fromHash.Length);
        Assert.NotEqual(fromHash, fromHashDifferentTime, StringComparer.Ordinal);
    }

    [Fact]
    public void RejectsMissingTitleAndUnusableLinks()
    {
        Assert.False(SourceEntry.TryCreate("id", "   ", "https://example.com/a", null, null, "en", Now, Now, true, 500, out _));
        Assert.False(SourceEntry.TryCreate("id", "Title", null, null, null, "en", Now, Now, true, 500, out _));
        Assert.False(SourceEntry.TryCreate("id", "Title", "/relative/path", null, null, "en", Now, Now, true, 500, out _));
        Assert.False(SourceEntry.TryCreate("id", "Title", "javascript:alert(1)", null, null, "en", Now, Now, true, 500, out _));
        Assert.False(SourceEntry.TryCreate("id", "Title", "file:///etc/passwd", null, null, "en", Now, Now, true, 500, out _));
    }

    [Fact]
    public void EnforcesTitleAndExcerptLimitsWithWordBoundaryEllipsis()
    {
        var longTitle = string.Join(' ', Enumerable.Repeat("architecture", 60));
        var longExcerpt = "Alpha beta gamma delta epsilon zeta eta theta";

        var created = SourceEntry.TryCreate(
            "guid-1",
            longTitle,
            "https://example.com/post",
            longExcerpt,
            rawItemLanguage: null,
            sourceLanguage: "en",
            rawPublishedAt: Now.AddMinutes(-10),
            now: Now,
            excerptPermitted: true,
            excerptMaxLength: 20,
            out var entry);

        Assert.True(created);
        Assert.NotNull(entry);
        Assert.True(entry.Title.Length <= SourceEntry.MaxTitleLength);
        Assert.EndsWith("\u2026", entry.Title, StringComparison.Ordinal);
        Assert.Equal("Alpha beta gamma\u2026", entry.Excerpt);
        Assert.True(entry.Excerpt!.Length <= 20);
    }

    [Fact]
    public void TruncatesSingleOversizedTokenWithinLimitAndOmitsExcerptWhenDisallowed()
    {
        var singleToken = new string('a', 60);
        var truncated = SourceEntry.TruncateAtWordBoundary(singleToken, 10);
        Assert.Equal(10, truncated.Length);
        Assert.EndsWith("\u2026", truncated, StringComparison.Ordinal);

        var created = SourceEntry.TryCreate(
            "guid-2",
            "Valid Title",
            "https://example.com/post",
            "Some excerpt text",
            rawItemLanguage: null,
            sourceLanguage: "en",
            rawPublishedAt: Now,
            now: Now,
            excerptPermitted: false,
            excerptMaxLength: 500,
            out var entry);

        Assert.True(created);
        Assert.Null(entry!.Excerpt);
    }

    [Fact]
    public void TreatsPublishedDateMoreThanOneHourInFutureAsUnknown()
    {
        Assert.True(SourceEntry.TryCreate(
            "id-1", "Title", "https://example.com/1", null, null, "en",
            Now.AddMinutes(59), Now, true, 500, out var withinSkew));
        Assert.True(SourceEntry.TryCreate(
            "id-2", "Title", "https://example.com/2", null, null, "en",
            Now.AddMinutes(61), Now, true, 500, out var farFuture));
        Assert.True(SourceEntry.TryCreate(
            "id-3", "Title", "https://example.com/3", null, null, "en",
            DateTimeOffset.MinValue, Now, true, 500, out var unsetDate));

        Assert.Equal(Now.AddMinutes(59), withinSkew!.PublishedAt);
        Assert.Null(farFuture!.PublishedAt);
        Assert.Null(unsetDate!.PublishedAt);
    }

    [Fact]
    public void ContentHashChangesOnlyWhenNormalisedContentChanges()
    {
        var published = Now.AddHours(-3);
        Assert.True(SourceEntry.TryCreate(
            "id-1", "  Hello   World ", "https://example.com/post", " First\n  line ", null, "en",
            published, Now, true, 500, out var first));
        Assert.True(SourceEntry.TryCreate(
            "id-1", "Hello World", "https://example.com/post", "First line", null, "en",
            published, Now.AddMinutes(15), true, 500, out var equivalent));
        Assert.True(SourceEntry.TryCreate(
            "id-1", "Hello World Updated", "https://example.com/post", "First line", null, "en",
            published, Now, true, 500, out var differentTitle));
        Assert.True(SourceEntry.TryCreate(
            "id-1", "Hello World", "https://example.com/post-2", "First line", null, "en",
            published, Now, true, 500, out var differentUrl));
        Assert.True(SourceEntry.TryCreate(
            "id-1", "Hello World", "https://example.com/post", "Second line", null, "en",
            published, Now, true, 500, out var differentExcerpt));
        Assert.True(SourceEntry.TryCreate(
            "id-1", "Hello World", "https://example.com/post", "First line", null, "en",
            published.AddMinutes(5), Now, true, 500, out var differentDate));

        Assert.Equal(first!.ContentHash, equivalent!.ContentHash);
        Assert.NotEqual(first.ContentHash, differentTitle!.ContentHash, StringComparer.Ordinal);
        Assert.NotEqual(first.ContentHash, differentUrl!.ContentHash, StringComparer.Ordinal);
        Assert.NotEqual(first.ContentHash, differentExcerpt!.ContentHash, StringComparer.Ordinal);
        Assert.NotEqual(first.ContentHash, differentDate!.ContentHash, StringComparer.Ordinal);
    }

    [Fact]
    public void OverridesSourceLanguageOnlyForVietnameseOrEnglish()
    {
        Assert.True(SourceEntry.TryCreate(
            "id-1", "Title", "https://example.com/1", null, "vi-VN", "en", Now, Now, true, 500, out var vietnamese));
        Assert.True(SourceEntry.TryCreate(
            "id-2", "Title", "https://example.com/2", null, "fr-FR", "en", Now, Now, true, 500, out var unsupported));

        Assert.Equal("vi", vietnamese!.Language);
        Assert.Equal("en", unsupported!.Language);
    }

    [Fact]
    public void SkipsEntriesWhoseLinkExceedsMaximumLengthAndAcceptsBoundaryLength()
    {
        const string prefix = "https://example.com/posts/";
        var exactLimitUrl = prefix + new string('a', SourceEntry.MaxOriginalUrlLength - prefix.Length);
        var oversizedUrl = prefix + new string('a', SourceEntry.MaxOriginalUrlLength - prefix.Length + 1);

        Assert.Equal(SourceEntry.MaxOriginalUrlLength, exactLimitUrl.Length);
        Assert.Equal(SourceEntry.MaxOriginalUrlLength + 1, oversizedUrl.Length);

        var accepted = SourceEntry.TryCreate(
            "guid-boundary", "Boundary Link", exactLimitUrl, null, null, "en", Now, Now, true, 500, out var boundaryEntry);
        var rejected = SourceEntry.TryCreate(
            "guid-oversized", "Oversized Link", oversizedUrl, null, null, "en", Now, Now, true, 500, out var oversizedEntry);

        Assert.True(accepted);
        Assert.NotNull(boundaryEntry);
        Assert.Equal(SourceEntry.MaxOriginalUrlLength, boundaryEntry.OriginalUrl.AbsoluteUri.Length);

        Assert.False(rejected);
        Assert.Null(oversizedEntry);
    }

    [Fact]
    public void HashesExternalIdsExceedingMaximumLengthToPrefixedSha256Hex()
    {
        var exactId = new string('g', SourceEntry.MaxExternalIdLength);
        var oversizedId = new string('g', SourceEntry.MaxExternalIdLength + 1);
        var expectedHash = FeedEntryLimits.HashedExternalIdPrefix +
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(oversizedId)));

        Assert.True(SourceEntry.TryCreate(
            exactId, "Exact External ID", "https://example.com/exact", null, null, "en", Now, Now, true, 500, out var exactEntry));
        Assert.True(SourceEntry.TryCreate(
            oversizedId, "Oversized External ID", "https://example.com/over", null, null, "en", Now, Now, true, 500, out var hashedEntry));

        Assert.Equal(exactId, exactEntry!.ExternalId);
        Assert.StartsWith("sha256:", hashedEntry!.ExternalId, StringComparison.Ordinal);
        Assert.Equal(71, hashedEntry.ExternalId.Length);
        Assert.Equal(expectedHash, hashedEntry.ExternalId);

        const string prefix = "https://example.com/long-fallback/";
        var longValidLink = prefix + new string('p', 1500 - prefix.Length);
        var expectedFallbackHash = FeedEntryLimits.HashedExternalIdPrefix +
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(longValidLink)));

        Assert.True(SourceEntry.TryCreate(
            rawExternalId: null, "Fallback Link External ID", longValidLink, null, null, "en", Now, Now, true, 500, out var fallbackEntry));
        Assert.Equal(71, fallbackEntry!.ExternalId.Length);
        Assert.Equal(expectedFallbackHash, fallbackEntry.ExternalId);
    }

    [Fact]
    public void EntryLengthLimitsAreSharedAcrossIngestionAndFeedDomains()
    {
        Assert.Equal(2048, FeedEntryLimits.MaxOriginalUrlLength);
        Assert.Equal(FeedEntryLimits.MaxOriginalUrlLength, SourceEntry.MaxOriginalUrlLength);
        Assert.Equal(FeedEntryLimits.MaxOriginalUrlLength, FeedItem.MaxUrlLength);

        Assert.Equal(1024, FeedEntryLimits.MaxExternalIdLength);
        Assert.Equal(FeedEntryLimits.MaxExternalIdLength, SourceEntry.MaxExternalIdLength);
        Assert.Equal(FeedEntryLimits.MaxExternalIdLength, FeedItem.MaxExternalIdLength);
    }
}
