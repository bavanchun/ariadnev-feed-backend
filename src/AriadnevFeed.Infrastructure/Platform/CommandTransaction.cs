using AriadnevFeed.Application;
using AriadnevFeed.Infrastructure.Persistence;

namespace AriadnevFeed.Infrastructure.Platform;

internal sealed class CommandTransaction(UnitOfWork unitOfWork) : ICommandTransaction
{
    public Task ExecuteAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(action, cancellationToken);
}
