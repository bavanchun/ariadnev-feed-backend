namespace AriadnevFeed.Application.Identity;

public sealed record GetCurrentUser(Guid UserId) : IQuery<CurrentUserView?>;
