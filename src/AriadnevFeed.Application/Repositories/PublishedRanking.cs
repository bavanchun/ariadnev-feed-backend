namespace AriadnevFeed.Application.Repositories;

public sealed record PublishedRanking(DateOnly AsOf, DateTimeOffset PublishedAt);
