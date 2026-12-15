namespace AriadnevFeed.Application.Repositories.Queries;

/// <summary>The place in the latest published week ranking, the place a day before, and how many were eligible.</summary>
public sealed record WeeklyRankView(int Current, int? Previous, int Eligible);
