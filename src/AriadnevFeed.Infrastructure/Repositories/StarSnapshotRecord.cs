namespace AriadnevFeed.Infrastructure.Repositories;

internal sealed class StarSnapshotRecord
{
    public Guid Id { get; set; }
    public Guid RepositoryId { get; set; }
    public DateOnly SnapshotDate { get; set; }
    public DateTimeOffset CapturedAt { get; set; }
    public int Stars { get; set; }
    public int Forks { get; set; }
}
