using System.Globalization;
using AriadnevFeed.Domain.Repositories;

namespace AriadnevFeed.Application.Repositories;

/// <summary>Which repositories become candidates, and how many may be tracked. Every number is configuration.</summary>
public sealed class DiscoveryCriteria
{
    public int RecentCreatedWithinDays { get; set; } = 30;

    public int RecentMinimumStars { get; set; } = 50;

    public int EstablishedMinimumStars { get; set; } = 500;

    public int EstablishedPushedWithinDays { get; set; } = 7;

    /// <summary>Watch events in one UTC day before a name from GH Archive is worth resolving.</summary>
    public int ArchiveMinimumWatchEvents { get; set; } = 5;

    public int ArchiveMinimumStars { get; set; } = 50;

    /// <summary>The most repositories that are active at once.</summary>
    public int Cap { get; set; } = 50_000;

    /// <summary>The search queries, the recently created first so that they get the places left under the cap.</summary>
    public IReadOnlyList<SearchQuery> Queries(DateOnly today) =>
    [
        new(Qualifier("created", today.AddDays(-RecentCreatedWithinDays)), RecentMinimumStars),
        new(Qualifier("pushed", today.AddDays(-EstablishedPushedWithinDays)), EstablishedMinimumStars),
    ];

    /// <summary>Why a repository is never tracked, or <see langword="null"/> when it may be.</summary>
    public static string? Rejection(GitHubRepositoryData repository, IReadOnlySet<string> excludedKeys)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(excludedKeys);

        return repository switch
        {
            { Metadata.IsFork: true } => "fork",
            { Metadata.IsArchived: true } => "archived",
            { IsDisabled: true } => "disabled",
            { IsMirror: true } => "mirror",
            _ when excludedKeys.Contains(repository.Metadata.FullName.Key) => "excluded",
            _ => null,
        };
    }

    /// <summary>The order places are given out in: the recently created first, then by stars.</summary>
    public IReadOnlyList<GitHubRepositoryData> InAdmissionOrder(
        IEnumerable<GitHubRepositoryData> candidates,
        DateOnly today)
    {
        var recentSince = today.AddDays(-RecentCreatedWithinDays);
        return
        [
            .. candidates
                .OrderByDescending(candidate =>
                    DateOnly.FromDateTime(candidate.Metadata.GitHubCreatedAt.UtcDateTime) >= recentSince)
                .ThenByDescending(candidate => candidate.Metadata.Stars)
                .ThenBy(candidate => candidate.Metadata.FullName.Key, StringComparer.Ordinal),
        ];
    }

    private static string Qualifier(string name, DateOnly since) =>
        string.Create(CultureInfo.InvariantCulture, $"{name}:>={since:yyyy-MM-dd}");
}
