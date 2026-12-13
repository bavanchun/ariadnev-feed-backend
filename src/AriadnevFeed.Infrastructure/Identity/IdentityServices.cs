using AriadnevFeed.Application;
using AriadnevFeed.Application.Identity;
using AriadnevFeed.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace AriadnevFeed.Infrastructure.Identity;

public static class IdentityServices
{
    public const string DataProtectionApplicationName = "AriadnevFeed";

    public static IServiceCollection AddIdentityModule(
        this IServiceCollection services,
        Action<IDataProtectionBuilder>? configureDataProtection = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddModuleDbContext<IdentityDbContext>();
        services.AddIdentityCore<ApplicationUser>(options =>
            {
                options.User.RequireUniqueEmail = false;
            })
            .AddRoles<IdentityRole<Guid>>()
            .AddEntityFrameworkStores<IdentityDbContext>();

        var dataProtection = services.AddDataProtection()
            .SetApplicationName(DataProtectionApplicationName)
            .PersistKeysToDbContext<IdentityDbContext>();
        configureDataProtection?.Invoke(dataProtection);

        services.AddScoped<IUserAccounts, UserAccounts>();
        services.AddScoped<ICommandValidator<LinkGitHubAccount>, LinkGitHubAccountValidator>();
        services.AddDispatcher()
            .AddCommand<LinkGitHubAccount, LinkGitHubAccountHandler>()
            .AddQuery<GetUserByGitHubId, UserSummary?, GetUserByGitHubIdHandler>()
            .AddQuery<GetCurrentUser, CurrentUserView?, GetCurrentUserHandler>();

        return services;
    }
}
