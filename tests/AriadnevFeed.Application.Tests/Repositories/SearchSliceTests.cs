using System.Globalization;
using System.Text.RegularExpressions;
using AriadnevFeed.Application.Repositories;
using AriadnevFeed.Domain.Repositories;
using Xunit;

namespace AriadnevFeed.Application.Tests.Repositories;

public sealed partial class SearchSliceTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task EveryRepositoryIsReadOnceThroughStarRangesThatFitTheResultLimit()
    {
        // Thick at the low end, as GitHub is: 4,700 repositories between 500 and 20,000 stars.
        var stars = Enumerable.Range(0, 4700).Select(index => 500 + (int)(19_500 * Math.Pow(index / 4699d, 4))).ToArray();
        var reader = new Index(stars);
        var read = new List<string>();

        var truncated = await SearchSlicer.ReadAsync(
            reader,
            new SearchQuery("pushed:>=2026-01-01", 500),
            page =>
            {
                read.AddRange(page.Select(repository => repository.NodeId));
                return Task.CompletedTask;
            },
            Token);

        Assert.Equal(0, truncated);
        Assert.Equal(stars.Length, read.Count);
        Assert.Equal(stars.Length, read.Distinct(StringComparer.Ordinal).Count());
        Assert.All(reader.Totals.Where(range => range.Read), range => Assert.InRange(range.Total, 0, 1000));
        Assert.All(reader.Queries, query => Assert.StartsWith("pushed:>=2026-01-01 stars:", query, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ASearchThatFitsIsReadWithoutSplitting()
    {
        var reader = new Index([.. Enumerable.Range(500, 250)]);
        var pages = 0;

        await SearchSlicer.ReadAsync(
            reader, new SearchQuery("q", 500), _ => { pages++; return Task.CompletedTask; }, Token);

        Assert.Equal(3, pages);
        Assert.All(reader.Queries, query => Assert.Equal("q stars:>=500", query));
    }

    [Fact]
    public async Task ASingleStarCountWithMoreThanTheLimitIsCutAndCounted()
    {
        var reader = new Index([.. Enumerable.Repeat(50, 1200)]);
        var read = 0;

        var truncated = await SearchSlicer.ReadAsync(
            reader, new SearchQuery("q", 50), page => { read += page.Count; return Task.CompletedTask; }, Token);

        Assert.Equal(1, truncated);
        Assert.Equal(1000, read);
    }

    /// <summary>Answers star range searches as GitHub does: most stars first, at most 1,000 results.</summary>
    private sealed partial class Index(int[] stars) : IGitHubRepositoryReader
    {
        private readonly GitHubRepositoryData[] _all =
        [
            .. stars.Select((count, index) => new GitHubRepositoryData(
                string.Create(CultureInfo.InvariantCulture, $"R_{index}"),
                new RepositoryMetadata(
                    RepositoryFullName.Create("owner", string.Create(CultureInfo.InvariantCulture, $"r{index}")),
                    null, null, [], null, null, false, false, count, 0, DateTimeOffset.UnixEpoch),
                false,
                false)).OrderByDescending(repository => repository.Metadata.Stars),
        ];

        public List<string> Queries { get; } = [];

        public List<(int Total, bool Read)> Totals { get; } = [];

        public Task<GitHubSearchPage> SearchAsync(string query, int page, CancellationToken cancellationToken)
        {
            Assert.InRange(page, 1, 10);
            Queries.Add(query);
            var range = Range().Match(query);
            var low = int.Parse(range.Groups["low"].Value + range.Groups["from"].Value, CultureInfo.InvariantCulture);
            var high = range.Groups["high"].Success
                ? int.Parse(range.Groups["high"].Value, CultureInfo.InvariantCulture)
                : int.MaxValue;
            var matching = _all.Where(repository => repository.Metadata.Stars >= low && repository.Metadata.Stars <= high).ToArray();
            Totals.Add((matching.Length, page > 1));
            return Task.FromResult(new GitHubSearchPage(
                matching.Length, false, [.. matching.Skip((page - 1) * 100).Take(100)]));
        }

        public Task<IReadOnlyList<GitHubReadOutcome>> ReadByNodeIdsAsync(
            IReadOnlyList<GitHubNodeReference> repositories, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<GitHubReadOutcome>> ResolveByNamesAsync(
            IReadOnlyList<RepositoryFullName> names, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        [GeneratedRegex(@"stars:(>=(?<low>\d+)|(?<from>\d+)\.\.(?<high>\d+))$", RegexOptions.ExplicitCapture, 1000)]
        private static partial Regex Range();
    }
}
