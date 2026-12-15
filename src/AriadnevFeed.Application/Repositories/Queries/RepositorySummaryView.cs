namespace AriadnevFeed.Application.Repositories.Queries;

/// <summary>
/// A repository with its recent growth. <see cref="Trend"/> holds the star totals of the
/// <see cref="RecentStars.TrendDays"/> days ending on <see cref="TrendEndsOn"/>, oldest first, with null for a day
/// without a count; both are null before the first count.
/// </summary>
public sealed record RepositorySummaryView(
    string Owner,
    string Name,
    string? Description,
    string? Language,
    IReadOnlyList<string> Topics,
    int Stars,
    StarGains Gains,
    IReadOnlyList<int?>? Trend,
    DateOnly? TrendEndsOn)
{
    public string FullName => $"{Owner}/{Name}";
}
