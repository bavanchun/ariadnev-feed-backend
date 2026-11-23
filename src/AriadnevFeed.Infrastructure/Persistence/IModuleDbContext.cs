namespace AriadnevFeed.Infrastructure.Persistence;

public interface IModuleDbContext
{
    static abstract string Schema { get; }
}
