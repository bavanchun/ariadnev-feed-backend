using System.Globalization;
using AriadnevFeed.Api.Hypermedia;
using AriadnevFeed.Application.Repositories.Queries;
using AriadnevFeed.Domain.Repositories;

namespace AriadnevFeed.Api.Repositories;

public static class RepositoryMapping
{
    public const string OriginalMediaType = "text/html";

    /// <summary>The URI template of a ranking under the API root <paramref name="apiRoot"/>.</summary>
    public static string RankingTemplate(string apiRoot) => $"{apiRoot}{RankingEndpoints.RoutePattern}{{?cursor,limit}}";

    /// <summary>The URI template of a repository under the API root <paramref name="apiRoot"/>.</summary>
    public static string RepositoryTemplate(string apiRoot) => $"{apiRoot}{RepositoryEndpoints.RoutePattern}";

    public static Uri OriginalUri(string owner, string name) =>
        new($"https://github.com/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}", UriKind.Absolute);

    /// <summary>The growth ratio as a percentage to two decimals, or null when there is no ratio.</summary>
    public static decimal? GrowthPercent(decimal? ratio) =>
        ratio is { } value ? Math.Round(value * 100m, 2, MidpointRounding.AwayFromZero) : null;

    public static RepositorySummary ToSummary(RepositorySummaryView view, RepositoryPaths paths)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(paths);

        return new RepositorySummary(
            view.FullName,
            view.Owner,
            view.Name,
            view.Description,
            view.Language,
            view.Topics,
            view.Stars,
            ToGains(view.Gains),
            view.Trend,
            view.TrendEndsOn,
            new RepositorySummaryLinks(
                new Link(paths.Repository(view.Owner, view.Name)),
                Original(view.Owner, view.Name)));
    }

    public static Ranking ToRanking(RankingPage page, int limit, string? cursor, RepositoryPaths paths)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, GetRanking.MinLimit);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, GetRanking.MaxLimit);

        var ranking = page.Ranking;
        var path = paths.Ranking(ranking.Period.ToKey());
        var next = page.Next is { } position
            ? new Link(PageHref(path, RepositoryCursors.EncodeRanking(position), limit))
            : null;
        var entries = page.Entries
            .Select(entry => new RankingEntry(
                entry.Rank,
                entry.PreviousRank,
                entry.Gain,
                GrowthPercent(entry.GrowthRatio),
                entry.StarsStart,
                entry.StarsEnd,
                new RankingEntryEmbedded(ToSummary(entry.Repository, paths))))
            .ToArray();

        return new Ranking(
            ranking.Period.ToKey(),
            ranking.AsOf,
            ranking.WindowStart,
            ranking.SnapshotAt,
            ranking.PublishedAt,
            ranking.EligibleCount,
            ranking.TrackedCount,
            [.. ranking.Languages.Select(language => new RankingLanguage(language.Language, language.Gain))],
            new RankingLinks(
                new Link(PageHref(path, cursor, limit)),
                new Link(paths.RepositoryTemplate, Templated: true),
                next),
            new RankingEmbedded(entries));
    }

    public static Repository ToRepository(RepositoryView view, RepositoryPaths paths)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(paths);

        var summary = view.Summary;
        return new Repository(
            summary.FullName,
            summary.Owner,
            summary.Name,
            summary.Description,
            summary.Language,
            summary.Topics,
            summary.Stars,
            ToGains(summary.Gains),
            summary.Trend,
            summary.TrendEndsOn,
            view.Forks,
            view.Licence,
            view.Homepage,
            view.TrackedSince,
            view.Archived,
            view.SnapshotAt,
            view.UpdatedAt,
            view.WeeklyRank is { } rank ? new WeeklyRank(rank.Current, rank.Previous, rank.Eligible) : null,
            view.WeeklyRankHistory,
            view.DailyNetChange,
            new RepositoryLinks(
                new Link(paths.Repository(summary.Owner, summary.Name)),
                new Link(paths.StarHistory(summary.Owner, summary.Name)),
                new Link(paths.RankingTemplate, Templated: true),
                Original(summary.Owner, summary.Name)),
            new RepositoryEmbedded([.. view.Related.Select(related => ToSummary(related, paths))]));
    }

    public static StarHistory ToStarHistory(StarHistoryView view, string? cursor, RepositoryPaths paths)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(paths);

        var path = paths.StarHistory(view.Owner, view.Name);
        var previous = view.PreviousWindowEnd is { } end
            ? new Link(CursorHref(path, RepositoryCursors.EncodeStarHistory(end)))
            : null;
        return new StarHistory(
            view.FullName,
            view.From,
            view.To,
            [.. view.Points.Select(point => new StarHistoryPoint(point.Date, point.Stars))],
            view.TrackedSince,
            new StarHistoryLinks(new Link(CursorHref(path, cursor)), previous));
    }

    public static string PageHref(string path, string? cursor, int limit)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return string.IsNullOrEmpty(cursor)
            ? string.Create(CultureInfo.InvariantCulture, $"{path}?limit={limit}")
            : string.Create(CultureInfo.InvariantCulture, $"{path}?cursor={Uri.EscapeDataString(cursor)}&limit={limit}");
    }

    private static string CursorHref(string path, string? cursor) =>
        string.IsNullOrEmpty(cursor) ? path : $"{path}?cursor={Uri.EscapeDataString(cursor)}";

    private static RepositoryGains ToGains(StarGains gains) => new(gains.Day, gains.Week, gains.Month);

    private static Link Original(string owner, string name) =>
        new(OriginalUri(owner, name).AbsoluteUri, Type: OriginalMediaType);
}
