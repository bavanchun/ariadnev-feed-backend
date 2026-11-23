using AriadnevFeed.Domain.Identity;

namespace AriadnevFeed.Application.Identity;

public interface IUserAccounts
{
    Task LinkGitHubAccountAsync(GitHubAccountProfile profile, CancellationToken cancellationToken);

    Task<UserSummary?> FindByGitHubIdAsync(GitHubAccountId accountId, CancellationToken cancellationToken);

    Task<CurrentUserView?> FindCurrentUserAsync(Guid userId, CancellationToken cancellationToken);
}
