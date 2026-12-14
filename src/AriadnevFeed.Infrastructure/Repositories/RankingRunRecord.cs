namespace AriadnevFeed.Infrastructure.Repositories;

internal sealed class RankingRunRecord
{
    public Guid Id { get; set; }
    public string Period { get; set; } = string.Empty;
    public DateOnly AsOf { get; set; }
    public DateOnly BaselineDate { get; set; }
    public int EligibleCount { get; set; }
    public DateTimeOffset ComputedAt { get; set; }
}
