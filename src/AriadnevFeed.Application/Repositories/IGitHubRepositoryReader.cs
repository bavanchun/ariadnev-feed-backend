using AriadnevFeed.Domain.Repositories;

namespace AriadnevFeed.Application.Repositories;

/// <summary>
/// Reads public repositories from GitHub. A failure of a whole request throws <see cref="GitHubReadException"/>;
/// a result per repository says what GitHub answered about that one.
/// </summary>
public interface IGitHubRepositoryReader
{
    /// <summary>Reads repositories by node identifier, in the order asked, in batches of 100.</summary>
    Task<IReadOnlyList<GitHubReadOutcome>> ReadByNodeIdsAsync(
        IReadOnlyList<GitHubNodeReference> repositories,
        CancellationToken cancellationToken);

    /// <summary>Reads repositories by <c>owner/name</c>, in the order asked, in batches of 50.</summary>
    Task<IReadOnlyList<GitHubReadOutcome>> ResolveByNamesAsync(
        IReadOnlyList<RepositoryFullName> names,
        CancellationToken cancellationToken);

    /// <summary>One page of 100 search results, most stars first. GitHub serves pages 1 to 10.</summary>
    Task<GitHubSearchPage> SearchAsync(string query, int page, CancellationToken cancellationToken);
}
