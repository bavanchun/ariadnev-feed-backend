namespace AriadnevFeed.Application.Repositories.Queries;

/// <summary>A window's counts, oldest first, and the day of the newest count before it, if any.</summary>
public sealed record StarHistoryRows(IReadOnlyList<StarPoint> Points, DateOnly? OlderCountOn);
