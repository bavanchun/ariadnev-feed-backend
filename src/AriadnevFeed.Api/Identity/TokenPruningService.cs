using Microsoft.Extensions.Options;
using OpenIddict.Abstractions;

namespace AriadnevFeed.Api.Identity;

internal sealed partial class TokenPruningService(
    IServiceScopeFactory scopes,
    IOptions<IdentityOptions> identityOptions,
    IConfiguration configuration,
    IHostEnvironment environment,
    TimeProvider clock,
    ILogger<TokenPruningService> logger) : BackgroundService
{
    private static readonly TimeSpan RetentionBuffer = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (environment.IsDevelopment() && string.IsNullOrWhiteSpace(configuration.GetConnectionString("platform")))
        {
            return;
        }

        var interval = identityOptions.Value.TokenPruningInterval;
        if (interval <= TimeSpan.Zero)
        {
            interval = TimeSpan.FromHours(6);
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, clock, stoppingToken).ConfigureAwait(false);
                await PruneOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                LogPruningFailure(logger, exception.GetType().Name);
            }
        }
    }

    private async Task PruneOnceAsync(CancellationToken cancellationToken)
    {
        var threshold = clock.GetUtcNow() - RetentionBuffer;
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var tokenManager = scope.ServiceProvider.GetRequiredService<IOpenIddictTokenManager>();
            var authorizationManager = scope.ServiceProvider.GetRequiredService<IOpenIddictAuthorizationManager>();

            var prunedTokens = await tokenManager.PruneAsync(threshold, cancellationToken).ConfigureAwait(false);
            var prunedAuthorizations = await authorizationManager.PruneAsync(threshold, cancellationToken).ConfigureAwait(false);
            LogPruningCompleted(logger, prunedTokens, prunedAuthorizations);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Pruned {TokenCount} expired tokens and {AuthorizationCount} inactive authorizations")]
    private static partial void LogPruningCompleted(ILogger logger, long tokenCount, long authorizationCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "OpenIddict token pruning failed with {FailureType}")]
    private static partial void LogPruningFailure(ILogger logger, string failureType);
}
