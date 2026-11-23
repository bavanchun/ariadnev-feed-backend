using AriadnevFeed.Domain.Ingestion;
using AriadnevFeed.Domain.Platform;
using Xunit;

namespace AriadnevFeed.Domain.Tests.Ingestion;

public sealed class FeedSourceTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void FailureBackoffDoublesUpToSixHourCapAndResetsOnSuccess()
    {
        var source = FeedSource.Create(
            MessageId.Create(BaseTime),
            "sample-feed",
            "Sample Feed",
            new Uri("https://example.com/feed.xml"),
            new Uri("https://example.com/"),
            "en",
            TimeSpan.FromMinutes(15),
            BaseTime);

        var expectedMinutes = new[] { 30, 60, 120, 240, 360, 360 };
        for (var i = 0; i < expectedMinutes.Length; i++)
        {
            source.ScheduleAfterFailure(BaseTime);
            Assert.Equal(i + 1, source.ConsecutiveFailures);
            Assert.Equal(BaseTime.AddMinutes(expectedMinutes[i]), source.NextFetchAt);
        }

        Assert.Equal(TimeSpan.FromHours(6), FeedSource.ComputeFailureBackoff(TimeSpan.FromMinutes(15), 50));
        Assert.Equal(TimeSpan.FromHours(6), FeedSource.ComputeFailureBackoff(TimeSpan.FromHours(12), 1));

        source.ScheduleAfterSuccess(BaseTime.AddHours(1));
        Assert.Equal(0, source.ConsecutiveFailures);
        Assert.Equal(BaseTime.AddHours(1).AddMinutes(15), source.NextFetchAt);
    }

    [Fact]
    public void ValidatesKeyLanguageAndPollIntervalBounds()
    {
        Assert.True(FeedSource.IsValidKey("web-dev-blog"));
        Assert.False(FeedSource.IsValidKey("Web_Dev"));
        Assert.False(FeedSource.IsValidKey("-leading-dash"));
        Assert.False(FeedSource.IsValidKey("double--dash"));

        Assert.Throws<ArgumentOutOfRangeException>(() => FeedSource.Create(
            MessageId.Create(BaseTime), "too-fast", "Fast",
            new Uri("https://example.com/feed.xml"), new Uri("https://example.com/"),
            "en", TimeSpan.FromMinutes(14), BaseTime));

        Assert.Throws<ArgumentOutOfRangeException>(() => FeedSource.Create(
            MessageId.Create(BaseTime), "too-slow", "Slow",
            new Uri("https://example.com/feed.xml"), new Uri("https://example.com/"),
            "en", TimeSpan.FromHours(25), BaseTime));

        Assert.Throws<ArgumentException>(() => FeedSource.Create(
            MessageId.Create(BaseTime), "bad-lang", "Bad",
            new Uri("https://example.com/feed.xml"), new Uri("https://example.com/"),
            "fr", TimeSpan.FromMinutes(30), BaseTime));
    }

    [Fact]
    public void UpdatesValidatorsAndNormalizesBlankETagToNull()
    {
        var source = FeedSource.Create(
            MessageId.Create(BaseTime),
            "sample-feed",
            "Sample Feed",
            new Uri("https://example.com/feed.xml"),
            new Uri("https://example.com/"),
            "vi",
            TimeSpan.FromMinutes(60),
            BaseTime);

        var modified = new DateTimeOffset(2026, 11, 23, 19, 0, 0, TimeSpan.FromHours(7));
        source.UpdateValidators("  \"v1\"  ", modified);
        Assert.Equal("\"v1\"", source.ETag);
        Assert.Equal(modified.ToUniversalTime(), source.LastModified);

        source.UpdateValidators("   ", lastModified: null);
        Assert.Null(source.ETag);
        Assert.Null(source.LastModified);
    }
}
