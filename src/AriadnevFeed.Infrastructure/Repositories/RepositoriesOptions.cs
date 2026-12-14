using AriadnevFeed.Application.Repositories;

namespace AriadnevFeed.Infrastructure.Repositories;

public sealed class RepositoriesOptions
{
    public const string SectionName = "Repositories";

    public RepositoryCollectionOptions Collection { get; } = new();

    public GitHubOptions GitHub { get; } = new();

    public RepositoryArchiveOptions Archive { get; } = new();

    public DiscoveryCriteria Discovery { get; } = new();

    public EvictionRule Eviction { get; } = new();

    /// <summary>Repositories, as <c>owner/name</c>, that are never tracked (abuse and star farming).</summary>
    public IList<string> ExcludedRepositories { get; } = [];
}
