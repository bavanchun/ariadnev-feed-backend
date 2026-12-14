namespace AriadnevFeed.Application.Repositories;

/// <summary>One search: a date qualifier and the fewest stars it looks for.</summary>
public sealed record SearchQuery(string Qualifier, int MinimumStars);
