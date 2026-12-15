using AriadnevFeed.Api.Repositories.Live;
using AriadnevFeed.Application.Repositories.Queries;
using AriadnevFeed.Domain.Repositories;
using AriadnevFeed.Infrastructure.Repositories;
using Microsoft.Extensions.Options;
using Xunit;

namespace AriadnevFeed.Api.ContractTests;

public sealed class RankingEventHubTests
{
    private static readonly DateOnly Day = new(2026, 12, 15);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task StreamsWaitForTheFirstReadingWhichQueuesNothing()
    {
        var hub = CreateHub();
        Assert.True(hub.TryOpen(out var queue));
        var recent = hub.ReadRecentAsync(Token);
        Assert.False(recent.IsCompleted);

        hub.Update([Publication(Day), Publication(Day.AddDays(-1))]);

        Assert.Equal([Day, Day.AddDays(-1)], (await recent).Select(static row => row.AsOf).ToArray());
        Assert.Equal(0, queue.Count);
    }

    [Fact]
    public async Task EveryPublicationNewerThanTheLastReadingIsQueuedOldestFirst()
    {
        var hub = CreateHub();
        hub.Update([Publication(Day)]);
        Assert.True(hub.TryOpen(out var queue));

        hub.Update([Publication(Day.AddDays(3)), Publication(Day.AddDays(2)), Publication(Day.AddDays(1)), Publication(Day)]);
        hub.Update([Publication(Day.AddDays(3)), Publication(Day.AddDays(2))]);

        Assert.Equal([Day.AddDays(1), Day.AddDays(2), Day.AddDays(3)], Drain(queue));
        Assert.Equal(Day.AddDays(3), (await hub.ReadRecentAsync(Token))[0].AsOf);
    }

    [Fact]
    public void AReaderThatNeverReadsHoldsOnlyTheNewestNotices()
    {
        var hub = CreateHub();
        hub.Update([]);
        Assert.True(hub.TryOpen(out var slow));

        for (var day = 0; day < 1000; day++)
        {
            hub.Update([Publication(Day.AddDays(day))]);
        }

        Assert.Equal(RankingEventHub.QueueCapacity, slow.Count);
        Assert.Equal(
            Enumerable.Range(1000 - RankingEventHub.QueueCapacity, RankingEventHub.QueueCapacity).Select(static day => Day.AddDays(day)).ToArray(),
            Drain(slow));

        hub.Close(slow);
        Assert.Equal(0, hub.OpenStreams);
        Assert.True(slow.Completion.IsCompleted);
    }

    [Fact]
    public void TheCapIsExactAndAClosedStreamGivesItsSlotBackOnce()
    {
        var hub = CreateHub(maxConnections: 2);
        Assert.True(hub.TryOpen(out var first));
        Assert.True(hub.TryOpen(out _));
        for (var attempt = 0; attempt < 5; attempt++)
        {
            Assert.False(hub.TryOpen(out _));
        }

        hub.Close(first);
        hub.Close(first);

        Assert.Equal(1, hub.OpenStreams);
        Assert.True(hub.TryOpen(out _));
        Assert.False(hub.TryOpen(out _));
    }

    private static RankingEventHub CreateHub(int maxConnections = 10) =>
        new(Options.Create(new RepositoryLiveOptions { MaxConnections = maxConnections }));

    private static RankingPublicationRow Publication(DateOnly asOf) =>
        new(asOf, [RankingPeriod.Day], new DateTimeOffset(asOf.ToDateTime(new TimeOnly(2, 0)), TimeSpan.Zero));

    private static DateOnly[] Drain(System.Threading.Channels.ChannelReader<RankingPublicationRow> queue)
    {
        var days = new List<DateOnly>();
        while (queue.TryRead(out var notice))
        {
            days.Add(notice.AsOf);
        }

        return [.. days];
    }
}
