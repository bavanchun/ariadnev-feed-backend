namespace AriadnevFeed.Application.Repositories.Queries;

public sealed class GetLatestPublicationsHandler(IRepositoryReader reader)
    : IQueryHandler<GetLatestPublications, IReadOnlyList<RankingPublicationRow>>
{
    public Task<IReadOnlyList<RankingPublicationRow>> HandleAsync(
        GetLatestPublications query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Take is < 1 or > GetLatestPublications.MaxTake)
        {
            throw new ArgumentException(
                $"A query may take between 1 and {GetLatestPublications.MaxTake} publications.",
                nameof(query));
        }

        return reader.ListLatestPublicationsAsync(query.Take, cancellationToken);
    }
}
