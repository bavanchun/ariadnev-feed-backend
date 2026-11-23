using Microsoft.Extensions.DependencyInjection;

namespace AriadnevFeed.Application;

public interface ICommandHandler<in TCommand> where TCommand : ICommand
{
    Task HandleAsync(TCommand command, CancellationToken cancellationToken);
}
