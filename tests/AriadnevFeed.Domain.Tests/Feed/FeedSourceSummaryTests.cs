using AriadnevFeed.Domain.Feed;
using Xunit;

namespace AriadnevFeed.Domain.Tests.Feed;

public sealed class FeedSourceSummaryTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void UpdatesOnEqualOrNewerTimestampAndIgnoresOlderUpdates()
    {
        var summary = FeedSourceSummary.Create(
            Guid.CreateVersion7(BaseTime),
            "web-dev-blog",
            "web.dev Blog",
            new Uri("https://web.dev/blog/"),
            BaseTime);

        Assert.False(summary.Update(
            "web-dev-old",
            "Old Name",
            new Uri("https://web.dev/old/"),
            BaseTime.AddMinutes(-1)));
        Assert.Equal("web.dev Blog", summary.Name);

        Assert.True(summary.Update(
            "web-dev-blog",
            "web.dev Engineering Blog",
            new Uri("https://web.dev/blog/"),
            BaseTime));
        Assert.Equal("web.dev Engineering Blog", summary.Name);

        Assert.True(summary.Update(
            "web-dev-blog",
            "web.dev Blog Updated",
            new Uri("https://web.dev/articles/"),
            BaseTime.AddMinutes(5)));
        Assert.Equal("web.dev Blog Updated", summary.Name);
        Assert.Equal(new Uri("https://web.dev/articles/"), summary.SiteUrl);
        Assert.Equal(BaseTime.AddMinutes(5), summary.UpdatedAt);
    }

    [Fact]
    public void RejectsEmptyIdAndNonHttpSiteUrl()
    {
        Assert.Throws<ArgumentException>(() => FeedSourceSummary.Create(
            Guid.Empty, "key", "Name", new Uri("https://web.dev/blog/"), BaseTime));

        Assert.Throws<ArgumentException>(() => FeedSourceSummary.Create(
            Guid.CreateVersion7(BaseTime), "key", "Name", new Uri("file:///etc/hosts"), BaseTime));
    }
}
