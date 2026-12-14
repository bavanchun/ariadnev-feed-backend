using AriadnevFeed.Application.Repositories;
using AriadnevFeed.Domain.Repositories;
using Xunit;

namespace AriadnevFeed.Application.Tests.Repositories;

public sealed class DiscoveryCriteriaTests
{
    private static readonly DateOnly Today = new(2026, 3, 31);

    private static readonly HashSet<string> NothingExcluded = new(StringComparer.Ordinal);

    [Fact]
    public void TheDefaultSearchesAskForRecentAndForEstablishedRepositories()
    {
        var queries = new DiscoveryCriteria().Queries(Today);

        Assert.Equal(
            [new SearchQuery("created:>=2026-03-01", 50), new SearchQuery("pushed:>=2026-03-24", 500)],
            queries);
    }

    [Theory]
    [InlineData(true, false, false, false, "fork")]
    [InlineData(false, true, false, false, "archived")]
    [InlineData(false, false, true, false, "disabled")]
    [InlineData(false, false, false, true, "mirror")]
    [InlineData(false, false, false, false, null)]
    public void ForksArchivedDisabledAndMirroredRepositoriesAreNeverTracked(
        bool fork, bool archived, bool disabled, bool mirror, string? expected)
    {
        var candidate = Candidate("owner", "name", 100, Today, fork, archived, disabled, mirror);

        Assert.Equal(expected, DiscoveryCriteria.Rejection(candidate, NothingExcluded));
    }

    [Fact]
    public void AnExcludedNameIsRefusedWhateverItsLetterCase()
    {
        var excluded = new HashSet<string>(StringComparer.Ordinal) { "owner/name" };

        Assert.Equal("excluded", DiscoveryCriteria.Rejection(Candidate("Owner", "Name", 100, Today), excluded));
    }

    [Fact]
    public void RecentlyCreatedRepositoriesComeFirstThenTheMostStarred()
    {
        var ordered = new DiscoveryCriteria().InAdmissionOrder(
            [
                Candidate("a", "old-small", 600, Today.AddDays(-400)),
                Candidate("a", "new-small", 60, Today.AddDays(-30)),
                Candidate("a", "old-large", 9000, Today.AddDays(-31)),
                Candidate("a", "new-large", 80, Today),
            ],
            Today);

        Assert.Equal(
            ["new-large", "new-small", "old-large", "old-small"],
            ordered.Select(candidate => candidate.Metadata.FullName.Name),
            StringComparer.Ordinal);
    }

    private static GitHubRepositoryData Candidate(
        string owner,
        string name,
        int stars,
        DateOnly created,
        bool fork = false,
        bool archived = false,
        bool disabled = false,
        bool mirror = false) =>
        new(
            $"R_{name}",
            new RepositoryMetadata(
                RepositoryFullName.Create(owner, name), null, null, [], null, null, fork, archived, stars, 0,
                new DateTimeOffset(created.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)),
            disabled,
            mirror);
}
