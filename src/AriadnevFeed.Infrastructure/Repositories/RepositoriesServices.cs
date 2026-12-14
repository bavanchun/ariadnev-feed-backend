using AriadnevFeed.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace AriadnevFeed.Infrastructure.Repositories;

public static class RepositoriesServices
{
    public static IServiceCollection AddRepositoriesModule(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddModuleDbContext<RepositoriesDbContext>();
        return services;
    }
}
