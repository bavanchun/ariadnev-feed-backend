namespace AriadnevFeed.Application.Repositories;

/// <summary>This process's hold on one run of a job.</summary>
public sealed record JobClaim(Guid Id, DateTimeOffset StartedAt);
