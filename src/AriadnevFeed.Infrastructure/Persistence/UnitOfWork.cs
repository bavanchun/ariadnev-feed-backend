using System.Data.Common;
using AriadnevFeed.Application.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace AriadnevFeed.Infrastructure.Persistence;

public sealed partial class UnitOfWork(
    ModuleConnection connection,
    IServiceProvider services,
    ILogger<UnitOfWork> logger) : IAfterCommit
{
    private readonly List<Action> _afterCommit = [];
    private bool _isActive;

    public bool HasActiveTransaction => _isActive;

    public void Run(Action effect)
    {
        ArgumentNullException.ThrowIfNull(effect);
        if (!_isActive)
        {
            throw new InvalidOperationException("An after-commit effect must be registered inside an active unit of work.");
        }

        _afterCommit.Add(effect);
    }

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
        var enlisted = new List<DbContext>(contexts.Length);
        Action[] committedEffects;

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
                committedEffects = [.. _afterCommit];
            }
            catch
            {
                await RollBackOnFailureAsync(transaction, enlisted).ConfigureAwait(false);
                throw;
            }
            finally
            {
                _isActive = false;
                _afterCommit.Clear();
                await DetachContextsAsync(enlisted).ConfigureAwait(false);
            }
        }

        RunCommittedEffects(committedEffects);
    }

    private void RunCommittedEffects(Action[] effects)
    {
        foreach (var effect in effects)
        {
            try
            {
                effect();
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // The work is committed; failing here would make a caller retry work that already happened.
                LogAfterCommitFailure(logger, exception.GetType().Name);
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

    private static async Task RollBackOnFailureAsync(NpgsqlTransaction transaction, List<DbContext> enlisted)
    {
        foreach (var context in enlisted)
        {
            context.ChangeTracker.Clear();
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "An after-commit effect failed with {FailureType}")]
    private static partial void LogAfterCommitFailure(ILogger logger, string failureType);
}
