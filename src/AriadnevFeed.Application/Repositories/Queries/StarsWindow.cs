namespace AriadnevFeed.Application.Repositories.Queries;

/// <summary>The days, both ends included, whose stored counts are read for one repository.</summary>
public sealed record StarsWindow(Guid RepositoryId, DateOnly FirstDay, DateOnly LastDay);
