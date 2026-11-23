using System.Data;
using Npgsql;

namespace AriadnevFeed.Infrastructure.Persistence;

public sealed class ModuleConnection(NpgsqlDataSource dataSource) : IAsyncDisposable, IDisposable
{
    private NpgsqlConnection? _connection;
    private bool _disposed;

    public NpgsqlConnection Connection
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _connection ??= dataSource.CreateConnection();
        }
    }

    public async ValueTask<NpgsqlConnection> GetOpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = Connection;
        if (connection.State == ConnectionState.Broken)
        {
            await connection.CloseAsync().ConfigureAwait(false);
        }

        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        return connection;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _connection?.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }

        _disposed = true;
        return _connection is null ? ValueTask.CompletedTask : _connection.DisposeAsync();
    }
}
