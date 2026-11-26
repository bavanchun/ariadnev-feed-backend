using System.Net;
using System.Net.Http.Headers;
using AriadnevFeed.Application;
using AriadnevFeed.Application.Feed;
using AriadnevFeed.Infrastructure.Platform;
using AriadnevFeed.Tests.GitHubStandIn;
using AriadnevFeed.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using RabbitMQ.Client;
using Xunit;

namespace AriadnevFeed.Ingestion.IntegrationTests.Feed;

public sealed class StandInDevelopmentFeedTests(PlatformContainers platform) : IClassFixture<PlatformContainers>
{
    private static readonly string[] QueueNames = ["platform.events", "platform.events.retry", "platform.events.dead"];

    [Fact]
    public async Task IngestsStandInDevelopmentFeedIntoMultiPageFeedReadModel()
    {
        using var timeLimit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeLimit.CancelAfter(TimeSpan.FromSeconds(60));
        var token = timeLimit.Token;

        await using var dataSource = NpgsqlDataSource.Create(platform.Postgres);
        await ResetStateAsync(dataSource, token);

        await using var standIn = await GitHubStandInServer.StartAsync(cancellationToken: token);
        await AssertDevelopmentFeedEndpointAsync(standIn.DevelopmentFeedEndpoint, token);

        await using var host = BuildHost(standIn.DevelopmentFeedEndpoint);
        await host.StartAsync(token);

        try
        {
            await UntilAsync(async () =>
                await CountAsync(dataSource, "SELECT count(*) FROM feed.items", token).ConfigureAwait(false) == DevelopmentFeedFixture.ExpectedEntryCount &&
                await CountAsync(dataSource, "SELECT count(*) FROM platform.inbox_messages", token).ConfigureAwait(false) == DevelopmentFeedFixture.ExpectedEntryCount,
                token);

            var page1 = await DispatchListAsync(host.Services, after: null, ListFeedItems.DefaultLimit, token);
            Assert.Equal(ListFeedItems.DefaultLimit, page1.Items.Count);
            Assert.NotNull(page1.Next);

            var page2 = await DispatchListAsync(host.Services, page1.Next, ListFeedItems.DefaultLimit, token);
            Assert.Equal(DevelopmentFeedFixture.ExpectedEntryCount - ListFeedItems.DefaultLimit, page2.Items.Count);
            Assert.Null(page2.Next);

            var allItems = page1.Items.Concat(page2.Items).ToList();
            Assert.Equal(DevelopmentFeedFixture.ExpectedEntryCount, allItems.Count);
            Assert.Equal(DevelopmentFeedFixture.ExpectedEntryCount, allItems.Select(static item => item.Id).Distinct().Count());
            AssertStrictDescendingOrder(allItems);
            Assert.All(allItems, static item =>
            {
                Assert.Equal("stand-in-development-feed", item.Source.Key);
                Assert.Equal("Stand-in Development Feed", item.Source.Name);
                Assert.StartsWith("https://standin.example.com/posts/", item.OriginalUrl.AbsoluteUri, StringComparison.Ordinal);
                Assert.False(string.IsNullOrWhiteSpace(item.Excerpt));
            });
            Assert.Contains(allItems, static item => string.Equals(item.Language, "en", StringComparison.Ordinal));
            Assert.Contains(allItems, static item => string.Equals(item.Language, "vi", StringComparison.Ordinal));
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    private static async Task AssertDevelopmentFeedEndpointAsync(Uri feedEndpoint, CancellationToken token)
    {
        using var client = new HttpClient();
        using var initial = await client.GetAsync(feedEndpoint, token).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.OK, initial.StatusCode);
        Assert.Equal("application/rss+xml", initial.Content.Headers.ContentType?.MediaType);
        Assert.NotNull(initial.Headers.ETag);
        Assert.False(initial.Headers.ETag.IsWeak);

        var body = await initial.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        Assert.Contains("dev-seed-01", body, StringComparison.Ordinal);
        Assert.Contains("dev-seed-30", body, StringComparison.Ordinal);

        using var conditionalRequest = new HttpRequestMessage(HttpMethod.Get, feedEndpoint);
        conditionalRequest.Headers.IfNoneMatch.Add(new EntityTagHeaderValue(initial.Headers.ETag.Tag));
        using var conditionalResponse = await client.SendAsync(conditionalRequest, token).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.NotModified, conditionalResponse.StatusCode);
    }

    private WebApplication BuildHost(Uri feedUrl)
    {
        var settings = new Dictionary<string, string?>(platform.ConnectionSettings, StringComparer.Ordinal)
        {
            ["Ingestion:PollTick"] = "00:00:00.100",
            ["Ingestion:BatchSize"] = "4",
            ["Ingestion:AllowPrivateAddresses"] = "true",
            ["Ingestion:Sources:0:Key"] = "stand-in-development-feed",
            ["Ingestion:Sources:0:Name"] = "Stand-in Development Feed",
            ["Ingestion:Sources:0:FeedUrl"] = feedUrl.AbsoluteUri,
            ["Ingestion:Sources:0:SiteUrl"] = "https://standin.example.com/",
            ["Ingestion:Sources:0:Language"] = "en",
            ["Ingestion:Sources:0:PollIntervalMinutes"] = "15",
            ["Ingestion:Sources:0:ApprovedOn"] = "2026-11-26",
            ["Ingestion:Sources:0:Licence"] = "CC0-1.0",
            ["Ingestion:Sources:0:TermsUrl"] = "https://standin.example.com/terms",
            ["Ingestion:Sources:0:ExcerptPermitted"] = "true",
            ["Ingestion:Sources:0:ExcerptMaxLength"] = "500",
        };

        return IngestionHost.Build(["--environment", Environments.Development], app =>
        {
            app.Configuration.AddInMemoryCollection(settings);
            app.WebHost.UseUrls("http://127.0.0.1:0");
            app.Services.Configure<MessagingOptions>(options =>
            {
                options.OutboxPollInterval = TimeSpan.FromMilliseconds(50);
                options.ReconnectDelay = TimeSpan.FromMilliseconds(50);
                options.InboxRetryDelay = TimeSpan.FromMilliseconds(200);
            });
        });
    }

    private static async Task<FeedItemPage> DispatchListAsync(
        IServiceProvider services,
        FeedItemPosition? after,
        int limit,
        CancellationToken token)
    {
        var scope = services.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var dispatcher = scope.ServiceProvider.GetRequiredService<Dispatcher>();
            return await dispatcher
                .QueryAsync<ListFeedItems, FeedItemPage>(new ListFeedItems(after, limit), token)
                .ConfigureAwait(false);
        }
    }

    private static void AssertStrictDescendingOrder(List<FeedItemView> items)
    {
        for (var i = 1; i < items.Count; i++)
        {
            var prev = items[i - 1];
            var curr = items[i];
            Assert.True(
                prev.ListedAt > curr.ListedAt || (prev.ListedAt == curr.ListedAt && prev.Id.CompareTo(curr.Id) > 0),
                $"Expected descending order at index {i}: ({prev.ListedAt:O}, {prev.Id}) before ({curr.ListedAt:O}, {curr.Id}).");
        }
    }

    private async Task ResetStateAsync(NpgsqlDataSource source, CancellationToken token)
    {
        var setup = source.CreateCommand("""
            TRUNCATE TABLE feed.items,
                           feed.sources,
                           platform.outbox_messages,
                           platform.inbox_messages,
                           ingestion.seen_entries,
                           ingestion.sources;
            """);
        await using (setup.ConfigureAwait(false))
        {
            await setup.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }

        var broker = await new ConnectionFactory { Uri = platform.Broker }.CreateConnectionAsync(token).ConfigureAwait(false);
        await using (broker.ConfigureAwait(false))
        {
            foreach (var queue in QueueNames)
            {
                try
                {
                    var channel = await broker.CreateChannelAsync(cancellationToken: token).ConfigureAwait(false);
                    await using (channel.ConfigureAwait(false))
                    {
                        _ = await channel.QueuePurgeAsync(queue, token).ConfigureAwait(false);
                    }
                }
                catch (RabbitMQ.Client.Exceptions.OperationInterruptedException)
                {
                    // Queue may not exist before the first host starts.
                }
            }
        }
    }

    private static async Task<long> CountAsync(NpgsqlDataSource source, string sql, CancellationToken token)
    {
        var command = source.CreateCommand(sql);
        await using (command.ConfigureAwait(false))
        {
            return Assert.IsType<long>(await command.ExecuteScalarAsync(token).ConfigureAwait(false));
        }
    }

    private static async Task UntilAsync(Func<Task<bool>> condition, CancellationToken token)
    {
        while (!await condition().ConfigureAwait(false))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), token).ConfigureAwait(false);
        }
    }
}
