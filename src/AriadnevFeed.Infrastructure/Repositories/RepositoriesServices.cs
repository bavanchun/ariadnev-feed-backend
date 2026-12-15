using System.Net;
using AriadnevFeed.Application;
using AriadnevFeed.Application.Repositories;
using AriadnevFeed.Application.Repositories.Queries;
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
        services.AddScoped<IRepositoryReader, RepositoryReader>();
        services.AddQuery<GetRanking, RankingResult, GetRankingHandler>();
        services.AddQuery<GetRepository, RepositoryView?, GetRepositoryHandler>();
        services.AddQuery<GetStarHistory, StarHistoryResult, GetStarHistoryHandler>();
        services.AddQuery<GetLatestPublications, IReadOnlyList<RankingPublicationRow>, GetLatestPublicationsHandler>();
        return services;
    }

    /// <summary>The settings of the ranking event stream, for the API host.</summary>
    public static IServiceCollection AddRepositoriesLiveOptions(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<RepositoryLiveOptions>()
            .Bind(configuration.GetSection(RepositoryLiveOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<RepositoryLiveOptions>, RepositoryLiveOptionsValidator>();
        return services;
    }

    /// <summary>
    /// The discovery, snapshot and ranking jobs' storage and GH Archive reader, for the Ingestion host only. Needs
    /// <see cref="AddRepositoriesGitHubClient"/>, which binds the options.
    /// </summary>
    public static IServiceCollection AddRepositoriesCollection(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddScoped<IRepositoryStore, RepositoryStore>();
        services.AddScoped<IRankingStore, RankingStore>();
        services.AddSingleton<IJobRunStore, JobRunStore>();
        services.AddSingleton<IPartitionMaintenance, PartitionMaintenance>();
        services.AddScoped<CandidateAdmission>();
        services.AddCommand<DiscoverFromSearch, DiscoverFromSearchHandler>();
        services.AddCommand<ImportArchiveCandidates, ImportArchiveCandidatesHandler>();
        services.AddCommand<RecordSnapshotBatch, RecordSnapshotBatchHandler>();
        services.AddCommand<MaintainRepositories, MaintainRepositoriesHandler>();
        services.AddCommand<ComputeRankings, ComputeRankingsHandler>();

        services.AddHttpClient<IArchiveReader, GhArchiveReader>(client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(provider =>
            {
                var settings = provider.GetRequiredService<IOptions<RepositoriesOptions>>().Value.Archive;
                var allowPrivateAddresses = settings.AllowPrivateAddresses;
                return new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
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
