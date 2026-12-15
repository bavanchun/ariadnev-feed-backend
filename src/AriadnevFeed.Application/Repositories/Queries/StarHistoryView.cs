namespace AriadnevFeed.Application.Repositories.Queries;

/// <summary>
/// The stored counts from <see cref="From"/> to <see cref="To"/>, oldest first: daily, and Mondays only where the
/// history was thinned. <see cref="PreviousWindowEnd"/> is where the next older window ends, or null at the start.
/// </summary>
public sealed record StarHistoryView(
    string Owner,
    string Name,
    DateOnly From,
    DateOnly To,
    IReadOnlyList<StarPoint> Points,
    DateOnly TrackedSince,
    DateOnly? PreviousWindowEnd)
{
    public string FullName => $"{Owner}/{Name}";
}
