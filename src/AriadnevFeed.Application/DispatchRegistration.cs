using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AriadnevFeed.Application;

public static partial class DispatchRegistration
{
    public static IServiceCollection AddDispatcher(this IServiceCollection services) =>
        services.AddScoped<Dispatcher>();

    public static IServiceCollection AddCommand<TCommand, THandler>(this IServiceCollection services)
        where TCommand : ICommand
        where THandler : class, ICommandHandler<TCommand>
    {
        services.AddScoped<THandler>();
        return services.AddScoped<ICommandHandler<TCommand>>(provider =>
            new LoggedCommand<TCommand>(
                new ValidatedCommand<TCommand>(
                    new TransactionalCommand<TCommand>(
                        provider.GetRequiredService<THandler>(),
                        provider.GetRequiredService<ICommandTransaction>()),
                    provider.GetServices<ICommandValidator<TCommand>>()),
                provider.GetRequiredService<ILogger<THandler>>()));
    }

    public static IServiceCollection AddQuery<TQuery, TResult, THandler>(this IServiceCollection services)
        where TQuery : IQuery<TResult>
        where THandler : class, IQueryHandler<TQuery, TResult>
    {
        services.AddScoped<THandler>();
        return services.AddScoped<IQueryHandler<TQuery, TResult>>(provider =>
            new LoggedQuery<TQuery, TResult>(
                provider.GetRequiredService<THandler>(),
                provider.GetRequiredService<ILogger<THandler>>()));
    }

    private sealed class LoggedCommand<TCommand>(ICommandHandler<TCommand> next, ILogger logger)
        : ICommandHandler<TCommand> where TCommand : ICommand
    {
        public Task HandleAsync(TCommand command, CancellationToken cancellationToken)
        {
            LogDispatch(logger, typeof(TCommand).Name);
            return next.HandleAsync(command, cancellationToken);
        }
    }

    private sealed class ValidatedCommand<TCommand>(
        ICommandHandler<TCommand> next,
        IEnumerable<ICommandValidator<TCommand>> validators) : ICommandHandler<TCommand> where TCommand : ICommand
    {
        public Task HandleAsync(TCommand command, CancellationToken cancellationToken)
        {
            foreach (var validator in validators)
            {
                validator.Validate(command);
            }

            return next.HandleAsync(command, cancellationToken);
        }
    }

    private sealed class TransactionalCommand<TCommand>(ICommandHandler<TCommand> next, ICommandTransaction transaction)
        : ICommandHandler<TCommand> where TCommand : ICommand
    {
        public Task HandleAsync(TCommand command, CancellationToken cancellationToken) =>
            transaction.ExecuteAsync(token => next.HandleAsync(command, token), cancellationToken);
    }

    private sealed class LoggedQuery<TQuery, TResult>(IQueryHandler<TQuery, TResult> next, ILogger logger)
        : IQueryHandler<TQuery, TResult> where TQuery : IQuery<TResult>
    {
        public Task<TResult> HandleAsync(TQuery query, CancellationToken cancellationToken)
        {
            LogDispatch(logger, typeof(TQuery).Name);
            return next.HandleAsync(query, cancellationToken);
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Dispatching {RequestType}")]
    private static partial void LogDispatch(ILogger logger, string requestType);
}
