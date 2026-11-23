using AriadnevFeed.Domain.Identity;

namespace AriadnevFeed.Application.Identity;

public sealed class GetUserByGitHubIdHandler(IUserAccounts accounts) : IQueryHandler<GetUserByGitHubId, UserSummary?>
{
    public Task<UserSummary?> HandleAsync(GetUserByGitHubId query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.GitHubId <= 0)
        {
            return Task.FromResult<UserSummary?>(null);
        }

        return accounts.FindByGitHubIdAsync(new GitHubAccountId(query.GitHubId), cancellationToken);
    }
}
