using Microsoft.Extensions.DependencyInjection;

namespace AriadnevFeed.Application;

public interface ICommandTransaction
{
    Task ExecuteAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken);
}
