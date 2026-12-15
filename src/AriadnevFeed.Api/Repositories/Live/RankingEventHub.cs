using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;
using AriadnevFeed.Application.Repositories;
using AriadnevFeed.Application.Repositories.Queries;
using AriadnevFeed.Infrastructure.Repositories;
using Microsoft.Extensions.Options;

namespace AriadnevFeed.Api.Repositories.Live;

/// <summary>
/// The open ranking streams of this instance. Each has a small queue that drops its oldest notice when full, so a
/// slow reader holds at most <see cref="QueueCapacity"/> notices, and the instance holds at most the configured
/// number of streams.
/// </summary>
public sealed class RankingEventHub(IOptions<RepositoryLiveOptions> options)
{
    /// <summary>Notices are idempotent, so a reader that falls this far behind only needs the newest ones.</summary>
    public const int QueueCapacity = 8;

    private static readonly BoundedChannelOptions QueueOptions = new(QueueCapacity)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
        SingleWriter = false,
    };

    private readonly int _maxConnections = options.Value.MaxConnections;
    private readonly ConcurrentDictionary<ChannelReader<RankingPublicationRow>, Channel<RankingPublicationRow>> _streams = new();
    private int _open;

    public int OpenStreams => Volatile.Read(ref _open);

    /// <summary>Takes a slot and a queue for a new stream, or returns false when every slot is taken.</summary>
    public bool TryOpen([NotNullWhen(true)] out ChannelReader<RankingPublicationRow>? reader)
    {
        if (Interlocked.Increment(ref _open) > _maxConnections)
        {
            Interlocked.Decrement(ref _open);
            RepositoriesTelemetry.LiveConnectionsRejected.Add(1);
            reader = null;
            return false;
        }

        var queue = Channel.CreateBounded<RankingPublicationRow>(QueueOptions);
        _streams[queue.Reader] = queue;
        RepositoriesTelemetry.LiveConnections.Add(1);
        reader = queue.Reader;
        return true;
    }

    /// <summary>Releases the slot and the queue of a stream. Closing a stream twice releases it once.</summary>
    public void Close(ChannelReader<RankingPublicationRow> reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        if (_streams.TryRemove(reader, out var queue))
        {
            queue.Writer.TryComplete();
            Interlocked.Decrement(ref _open);
            RepositoriesTelemetry.LiveConnections.Add(-1);
        }
    }

    /// <summary>Queues the notice on every open stream without waiting for any reader.</summary>
    public void Publish(RankingPublicationRow publication)
    {
        ArgumentNullException.ThrowIfNull(publication);
        foreach (var queue in _streams.Values)
        {
            queue.Writer.TryWrite(publication);
        }
    }
}
