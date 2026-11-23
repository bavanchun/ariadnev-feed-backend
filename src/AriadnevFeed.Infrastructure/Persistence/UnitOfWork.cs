using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace AriadnevFeed.Infrastructure.Persistence;

public sealed class UnitOfWork(ModuleConnection connection, IServiceProvider services)
{
    private bool _isActive;

    public bool HasActiveTransaction => _isActive;

    public async Task ExecuteAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (_isActive)
        {
            throw new InvalidOperationException("A unit of work transaction is already active in this scope.");
        }

        var contexts = ResolveModuleContexts();
        var dbConnection = await connection.GetOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var transaction = await dbConnection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var committed = false;
        var enlisted = new List<DbContext>(contexts.Length);

        await using (transaction.ConfigureAwait(false))
        {
            try
            {
                foreach (var context in contexts)
                {
                    await context.Database.UseTransactionAsync(transaction, cancellationToken).ConfigureAwait(false);
                    enlisted.Add(context);
                }

                _isActive = true;
                await action(cancellationToken).ConfigureAwait(false);
                await SaveChangesAsync(enlisted, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                committed = true;
            }
            catch
            {
                await RollBackOnFailureAsync(transaction, enlisted, committed).ConfigureAwait(false);
                throw;
            }
            finally
            {
                _isActive = false;
                await DetachContextsAsync(enlisted).ConfigureAwait(false);
            }
        }
    }

    private static async Task SaveChangesAsync(List<DbContext> enlisted, CancellationToken cancellationToken)
    {
        foreach (var context in enlisted)
        {
            if (context.ChangeTracker.HasChanges())
            {
                await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static async Task RollBackOnFailureAsync(NpgsqlTransaction transaction, List<DbContext> enlisted, bool committed)
    {
        foreach (var context in enlisted)
        {
            context.ChangeTracker.Clear();
        }

        if (committed)
        {
            return;
        }

        try
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is DbException or IOException or ObjectDisposedException or InvalidOperationException)
        {
            // Keep the original failure if the connection or transaction already aborted.
        }
    }

    private static async Task DetachContextsAsync(List<DbContext> enlisted)
    {
        foreach (var context in enlisted)
        {
            await context.Database.UseTransactionAsync(transaction: null, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private DbContext[] ResolveModuleContexts()
    {
        var resolved = new List<DbContext>();
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var registration in services.GetServices<ModuleDbContextRegistration.RegisteredModuleContext>())
        {
            if (seen.Add(registration.Context))
            {
                resolved.Add(registration.Context);
            }
        }

        return resolved.ToArray();
    }
}
