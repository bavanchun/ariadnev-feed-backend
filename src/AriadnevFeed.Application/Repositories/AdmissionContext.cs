namespace AriadnevFeed.Application.Repositories;

/// <summary>What admission needs to know besides the candidates themselves.</summary>
public sealed record AdmissionContext(
    DiscoveryCriteria Criteria,
    EvictionRule Eviction,
    IReadOnlySet<string> ExcludedKeys,
    DateTimeOffset Now);
