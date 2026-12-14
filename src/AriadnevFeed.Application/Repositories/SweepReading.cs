namespace AriadnevFeed.Application.Repositories;

/// <summary>A repository the sweep asked for, and what GitHub answered.</summary>
public sealed record SweepReading(SweepTarget Target, GitHubReadOutcome Outcome);
