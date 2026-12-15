using AriadnevFeed.Domain.Repositories;

namespace AriadnevFeed.Application.Repositories.Queries;

/// <summary>
/// A window of a shown repository's star history ending on <see cref="WindowEnd"/>, or on its latest count when
/// that is null.
/// </summary>
public sealed record GetStarHistory(RepositoryFullName FullName, DateOnly? WindowEnd) : IQuery<StarHistoryResult>
{
    public const int WindowDays = 366;
}
