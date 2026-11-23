using RabbitMQ.Client;

namespace AriadnevFeed.Infrastructure.Platform;

internal sealed class BrokerConnection(ConnectionFactory factory) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IConnection? _connection;
    private bool _disposed;

    public bool IsOpen => Volatile.Read(ref _connection)?.IsOpen == true;

    public async ValueTask<bool> CheckOpenAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        if (Volatile.Read(ref _connection) is { } existing)
        {
            return existing.IsOpen;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_connection is not null)
            {
                return _connection.IsOpen;
            }

            var created = await factory.CreateConnectionAsync(cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _connection, created);
            return created.IsOpen;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Volatile.Read(ref _disposed))
        {
            return;
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        IConnection? connection;
        try
        {
            if (_disposed)
            {
                return;
            }

            Volatile.Write(ref _disposed, true);
            connection = _connection;
            _connection = null;
        }
        finally
        {
            _gate.Release();
        }

        if (connection is not null)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }

        _gate.Dispose();
    }
}
