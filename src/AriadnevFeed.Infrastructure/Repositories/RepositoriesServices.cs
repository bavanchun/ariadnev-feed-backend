using System.Net;
using AriadnevFeed.Application.Repositories;
using AriadnevFeed.Infrastructure.Outbound;
using AriadnevFeed.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace AriadnevFeed.Infrastructure.Repositories;

public static class RepositoriesServices
{
    public static IServiceCollection AddRepositoriesModule(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddModuleDbContext<RepositoriesDbContext>();
        return services;
    }

    /// <summary>For the Ingestion host only, which is the one that reaches the internet and holds the token.</summary>
    public static IServiceCollection AddRepositoriesGitHubClient(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<RepositoriesOptions>()
            .Bind(configuration.GetSection(RepositoriesOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<RepositoriesOptions>, RepositoriesOptionsValidator>();
        services.AddSingleton<GitHubRequestGate>();

        services.AddHttpClient<IGitHubRepositoryReader, GitHubClient>(client => client.Timeout = Timeout.InfiniteTimeSpan)
            .RedactLoggedHeaders(static _ => true)
            .ConfigurePrimaryHttpMessageHandler(provider =>
            {
                var settings = provider.GetRequiredService<IOptions<RepositoriesOptions>>().Value.GitHub;
                var allowPrivateAddresses = settings.AllowPrivateAddresses;
                return new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
                    ConnectTimeout = settings.ConnectTimeout,
                    PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                    UseCookies = false,
                    UseProxy = false,
                    ConnectCallback = (context, cancellationToken) =>
                        AddressGuard.ConnectAsync(context, allowPrivateAddresses, cancellationToken),
                };
            });

        return services;
    }
}
