using AriadnevFeed.Domain.Repositories;

namespace AriadnevFeed.Application.Repositories.Queries;

/// <summary>A shown repository by its current or a former name, or null.</summary>
public sealed record GetRepository(RepositoryFullName FullName) : IQuery<RepositoryView?>
{
    public const int WeeklyRankDays = 30;
    public const int MaxRelated = 4;
}
