namespace AriadnevFeed.Application.Repositories;

public enum GitHubFailure
{
    Unauthorized,
    RateLimited,
    Redirected,
    HttpStatus,
    Timeout,
    Transport,
    BlockedAddress,
    ResponseTooLarge,
    InvalidResponse,
}
