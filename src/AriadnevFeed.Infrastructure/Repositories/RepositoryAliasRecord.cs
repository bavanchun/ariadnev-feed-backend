namespace AriadnevFeed.Infrastructure.Repositories;

/// <summary>A former <c>owner/name</c> of a renamed repository.</summary>
internal sealed class RepositoryAliasRecord
{
    public Guid Id { get; set; }
    public string FullNameKey { get; set; } = string.Empty;
    public Guid RepositoryId { get; set; }
    public DateTimeOffset RetiredAt { get; set; }
}
