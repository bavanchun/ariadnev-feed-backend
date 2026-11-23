using AriadnevFeed.Application;
using AriadnevFeed.Application.Platform;
using AriadnevFeed.Domain.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;
using RabbitMQ.Client;
using StackExchange.Redis;

namespace AriadnevFeed.Infrastructure.Platform;

public static class PlatformServices
{
    private static readonly string[] ReadyTags = ["ready"];

    public static IServiceCollection AddPlatform(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(provider =>
        {
            var configuration = provider.GetRequiredService<IConfiguration>();
            return NpgsqlDataSource.Create(ConnectionString(configuration, "platform"));
        });
        services.AddDbContext<PlatformDbContext>((provider, options) =>
            ConfigureDatabase(options, provider.GetRequiredService<NpgsqlDataSource>()));
        services.AddSingleton<IConnectionMultiplexer>(provider =>
            ConnectionMultiplexer.Connect(ConnectionString(provider.GetRequiredService<IConfiguration>(), "valkey")));
        services.AddSingleton(provider => new ConnectionFactory
        {
            Uri = new Uri(ConnectionString(provider.GetRequiredService<IConfiguration>(), "broker")),
            AutomaticRecoveryEnabled = true,
        });
        services.AddSingleton<BrokerConnection>();
        services.AddScoped<IOutbox, Outbox>();
        services.AddScoped<ICommandTransaction, CommandTransaction>();
        services.AddScoped<IPlatformReadiness, PlatformReadiness>();
        services.AddDispatcher().AddQuery<GetStatus, PlatformStatus, GetStatusHandler>();
        services.AddHealthChecks()
            .AddCheck<PostgresHealth>("postgres", tags: ReadyTags)
            .AddCheck<ValkeyHealth>("valkey", tags: ReadyTags)
            .AddCheck<RabbitMqHealth>("rabbitmq", tags: ReadyTags);
        return services;
    }

    public static IServiceCollection AddPlatformMessaging(this IServiceCollection services)
    {
        services.AddHostedService<OutboxPublisher>();
        services.AddHostedService<InboxConsumer>();
        return services;
    }

    public static IServiceCollection AddIntegrationEvent<TEvent, THandler>(this IServiceCollection services)
        where TEvent : IIntegrationEvent
        where THandler : class, IIntegrationEventProcessor<TEvent>
    {
        services.AddScoped<IIntegrationEventProcessor<TEvent>, THandler>();
        services.AddSingleton<IEventDelivery, EventDelivery<TEvent>>();
        return services;
    }

    internal static void ConfigureDatabase(DbContextOptionsBuilder options, NpgsqlDataSource dataSource) =>
        options.UseNpgsql(dataSource, config => config.MigrationsHistoryTable("__ef_migrations", PlatformDbContext.Schema));

    private static string ConnectionString(IConfiguration configuration, string name) =>
        configuration.GetConnectionString(name) ?? throw new InvalidOperationException($"Missing connection configuration for {name}.");
}
