namespace AriadnevFeed.Application.Identity;

public sealed class GetCurrentUserHandler(IUserAccounts accounts) : IQueryHandler<GetCurrentUser, CurrentUserView?>
{
    public Task<CurrentUserView?> HandleAsync(GetCurrentUser query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.UserId == Guid.Empty)
        {
            return Task.FromResult<CurrentUserView?>(null);
        }

        return accounts.FindCurrentUserAsync(query.UserId, cancellationToken);
    }
}
