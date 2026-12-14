using AriadnevFeed.Domain.Repositories;

namespace AriadnevFeed.Application.Repositories;

/// <summary>A tracked repository as admission sees it. <see cref="Stars"/> is the count last read from GitHub.</summary>
public sealed record TrackedReference(Guid Id, RepositoryState State, int Stars);
