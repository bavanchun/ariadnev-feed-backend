using Microsoft.Extensions.Options;

namespace AriadnevFeed.Infrastructure.Repositories;

internal sealed class RepositoryLiveOptionsValidator : IValidateOptions<RepositoryLiveOptions>
{
    // Cloudflare closes a proxied connection that stays silent for 125 seconds.
    private static readonly TimeSpan MaxHeartbeatInterval = TimeSpan.FromSeconds(100);
    private static readonly TimeSpan MaxInterval = TimeSpan.FromHours(1);

    public ValidateOptionsResult Validate(string? name, RepositoryLiveOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var errors = new List<string>();
        if (options.PollInterval <= TimeSpan.Zero || options.PollInterval > MaxInterval)
        {
            errors.Add("Repositories:Live:PollInterval must be greater than zero and at most one hour.");
        }

        if (options.HeartbeatInterval <= TimeSpan.Zero || options.HeartbeatInterval > MaxHeartbeatInterval)
        {
            errors.Add("Repositories:Live:HeartbeatInterval must be greater than zero and at most 100 seconds.");
        }

        if (options.MaxLifetime <= options.HeartbeatInterval || options.MaxLifetime > MaxInterval)
        {
            errors.Add("Repositories:Live:MaxLifetime must be longer than HeartbeatInterval and at most one hour.");
        }

        if (options.MaxConnections < 1)
        {
            errors.Add("Repositories:Live:MaxConnections must be at least 1.");
        }

        return errors.Count > 0 ? ValidateOptionsResult.Fail(errors) : ValidateOptionsResult.Success;
    }
}
