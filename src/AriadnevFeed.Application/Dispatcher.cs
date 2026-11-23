using Microsoft.Extensions.DependencyInjection;

namespace AriadnevFeed.Application;

public sealed class Dispatcher(IServiceProvider services)
{
    public Task SendAsync<TCommand>(TCommand command, CancellationToken cancellationToken)
        where TCommand : ICommand =>
        services.GetRequiredService<ICommandHandler<TCommand>>().HandleAsync(command, cancellationToken);

    public Task<TResult> QueryAsync<TQuery, TResult>(TQuery query, CancellationToken cancellationToken)
        where TQuery : IQuery<TResult> =>
        services.GetRequiredService<IQueryHandler<TQuery, TResult>>().HandleAsync(query, cancellationToken);
}
