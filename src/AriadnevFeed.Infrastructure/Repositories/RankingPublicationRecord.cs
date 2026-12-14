namespace AriadnevFeed.Infrastructure.Repositories;

internal sealed class RankingPublicationRecord
{
    public Guid Id { get; set; }
    public DateOnly AsOf { get; set; }
    public string[] Periods { get; set; } = [];
    public DateTimeOffset PublishedAt { get; set; }
}
