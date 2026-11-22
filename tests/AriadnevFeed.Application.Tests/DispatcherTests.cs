using AriadnevFeed.Application.Platform;
using AriadnevFeed.Domain.Platform;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace AriadnevFeed.Application.Tests;

public sealed class DispatcherTests
{
    [Fact]
    public async Task RunsLogValidationTransactionAndHandlerInOrder()
    {
        var record = new CallRecord();
        var services = new ServiceCollection()
            .AddSingleton(record)
            .AddSingleton<ILogger<RecordingHandler>, RecordingLogger>()
            .AddScoped<ICommandValidator<RecordingCommand>, RecordingValidator>()
            .AddScoped<ICommandTransaction, RecordingTransaction>()
            .AddDispatcher()
            .AddCommand<RecordingCommand, RecordingHandler>();
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = provider.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<Dispatcher>();

        await dispatcher.SendAsync(new RecordingCommand(), TestContext.Current.CancellationToken);

        Assert.Equal(["log", "validate", "transaction", "handle", "commit"], record.Calls);
    }

    [Fact]
    public void FailsWhenHandlerIsUnregistered()
    {
        using var provider = new ServiceCollection().AddDispatcher().BuildServiceProvider();
        using var scope = provider.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<Dispatcher>();

        Assert.Throws<InvalidOperationException>(() =>
        {
            _ = dispatcher.QueryAsync<GetStatus, PlatformStatus>(new GetStatus(), TestContext.Current.CancellationToken);
        });
    }

    private sealed record RecordingCommand : ICommand;

    private sealed class CallRecord
    {
        public List<string> Calls { get; } = [];
    }

    private sealed class RecordingHandler(CallRecord record) : ICommandHandler<RecordingCommand>
    {
        public Task HandleAsync(RecordingCommand command, CancellationToken cancellationToken)
        {
            record.Calls.Add("handle");
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingValidator(CallRecord record) : ICommandValidator<RecordingCommand>
    {
        public void Validate(RecordingCommand command) => record.Calls.Add("validate");
    }

    private sealed class RecordingTransaction(CallRecord record) : ICommandTransaction
    {
        public async Task ExecuteAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken)
        {
            record.Calls.Add("transaction");
            await action(cancellationToken).ConfigureAwait(false);
            record.Calls.Add("commit");
        }
    }

    private sealed class RecordingLogger(CallRecord record) : ILogger<RecordingHandler>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Debug;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => record.Calls.Add("log");
    }
}
