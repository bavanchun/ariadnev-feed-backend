namespace AriadnevFeed.Application.Repositories.Queries;

/// <summary>Net stars gained over the last 1, 7 and 30 days. Each is null when its starting count is unknown.</summary>
public sealed record StarGains(int? Day, int? Week, int? Month)
{
    public static StarGains None { get; } = new(null, null, null);
}
