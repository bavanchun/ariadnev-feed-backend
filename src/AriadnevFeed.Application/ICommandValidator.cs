using Microsoft.Extensions.DependencyInjection;

namespace AriadnevFeed.Application;

public interface ICommandValidator<in TCommand> where TCommand : ICommand
{
    void Validate(TCommand command);
}
