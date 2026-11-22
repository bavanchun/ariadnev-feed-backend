using AriadnevFeed.Domain.Platform;

namespace AriadnevFeed.Application.Platform;

public sealed record GetStatus : IQuery<PlatformStatus>;
