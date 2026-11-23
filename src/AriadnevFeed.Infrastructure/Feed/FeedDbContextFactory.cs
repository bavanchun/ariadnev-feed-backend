using AriadnevFeed.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AriadnevFeed.Infrastructure.Feed;

internal sealed class FeedDbContextFactory : ModuleDbContextFactory<FeedDbContext>
{
    protected override FeedDbContext Create(DbContextOptions<FeedDbContext> options) =>
        new(options);
}
