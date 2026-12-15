namespace AriadnevFeed.Application.Repositories.Queries;

/// <summary>One stored daily star count of one repository.</summary>
public sealed record DailyStars(Guid RepositoryId, DateOnly Date, int Stars, DateTimeOffset CapturedAt);
