using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;
using AriadnevFeed.Application.Repositories;
using AriadnevFeed.Application.Repositories.Queries;
using AriadnevFeed.Infrastructure.Repositories;
using Microsoft.Extensions.Options;

namespace AriadnevFeed.Api.Repositories.Live;

/// <summary>
/// The open ranking streams of this instance and the newest publications the watcher last read. A stream reads
/// those from here, never from the database, so an open stream holds no database connection. Each stream has a
/// small queue that drops its oldest notice when full, so a slow reader holds at most <see cref="QueueCapacity"/>
/// notices, and the instance holds at most the configured number of streams.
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
    private readonly Lock _gate = new();
    private readonly Dictionary<ChannelReader<RankingPublicationRow>, Channel<RankingPublicationRow>> _streams = [];
    private readonly TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IReadOnlyList<RankingPublicationRow> _recent = [];

    public int OpenStreams
    {
        get
        {
            lock (_gate)
            {
                return _streams.Count;
            }
        }
    }

    /// <summary>Takes a slot and a queue for a new stream, or returns false when every slot is taken.</summary>
    public bool TryOpen([NotNullWhen(true)] out ChannelReader<RankingPublicationRow>? reader)
    {
        lock (_gate)
        {
            if (_streams.Count >= _maxConnections)
            {
                RepositoriesTelemetry.LiveConnectionsRejected.Add(1);
                reader = null;
                return false;
            }

            var queue = Channel.CreateBounded<RankingPublicationRow>(QueueOptions);
            _streams[queue.Reader] = queue;
            reader = queue.Reader;
        }

        RepositoriesTelemetry.LiveConnections.Add(1);
        return true;
    }

    /// <summary>Releases the slot and the queue of a stream. Closing a stream twice releases it once.</summary>
    public void Close(ChannelReader<RankingPublicationRow> reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        Channel<RankingPublicationRow>? queue;
        lock (_gate)
        {
            if (!_streams.Remove(reader, out queue))
            {
                return;
            }
        }

        queue.Writer.TryComplete();
        RepositoriesTelemetry.LiveConnections.Add(-1);
    }

    /// <summary>
    /// The newest publications, newest first, once the watcher has read them at least once. A stream reads them
    /// after it opened its queue, so a publication that arrives in between is in one or the other, or both.
    /// </summary>
    public async Task<IReadOnlyList<RankingPublicationRow>> ReadRecentAsync(CancellationToken cancellationToken)
    {
        await _loaded.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            return _recent;
        }
    }

    /// <summary>
    /// Records what the watcher read, newest first. The first reading only sets what streams start from; every
    /// later one queues, oldest first, each publication newer than the newest already known on every open stream.
    /// </summary>
    public void Update(IReadOnlyList<RankingPublicationRow> latest)
    {
        ArgumentNullException.ThrowIfNull(latest);
        lock (_gate)
        {
            var known = _recent.Count > 0 ? _recent[0].AsOf : (DateOnly?)null;
            _recent = [.. latest];
            if (!_loaded.Task.IsCompleted)
            {
                _loaded.SetResult();
                return;
            }

            foreach (var publication in latest.Where(row => known is null || row.AsOf > known).OrderBy(row => row.AsOf))
            {
                foreach (var queue in _streams.Values)
                {
                    queue.Writer.TryWrite(publication);
                }
            }
        }
    }
}
