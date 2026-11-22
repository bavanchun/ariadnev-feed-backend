using System.Text.Json;
using AriadnevFeed.Application;
using AriadnevFeed.Application.Platform;
using Microsoft.EntityFrameworkCore;

namespace AriadnevFeed.Infrastructure.Platform;

internal sealed class CommandTransaction(PlatformDbContext database) : ICommandTransaction
{
    public async Task ExecuteAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken)
    {
        var transaction = await database.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (transaction.ConfigureAwait(false))
        {
            try
            {
                await action(cancellationToken).ConfigureAwait(false);
                await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                database.ChangeTracker.Clear();
                throw;
            }
        }
    }
}
