namespace AriadnevFeed.Application.Repositories;

public interface IPartitionMaintenance
{
    /// <summary>
    /// Creates the monthly star snapshot partitions from <paramref name="from"/> through <paramref name="through"/>.
    /// Returns the first day of each month that has no partition afterwards.
    /// </summary>
    Task<IReadOnlyList<DateOnly>> EnsureAsync(DateOnly from, DateOnly through, CancellationToken cancellationToken);
}
