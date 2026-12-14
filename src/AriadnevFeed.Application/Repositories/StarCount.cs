namespace AriadnevFeed.Application.Repositories;

/// <summary>One day's star and fork count of one repository.</summary>
public sealed record StarCount(Guid RepositoryId, DateOnly Date, DateTimeOffset CapturedAt, int Stars, int Forks);
