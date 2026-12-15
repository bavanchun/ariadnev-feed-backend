using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using AriadnevFeed.Api.Hypermedia;
using AriadnevFeed.Api.Repositories.Live;
using AriadnevFeed.Tests.Support;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace AriadnevFeed.Api.IntegrationTests.Repositories;

/// <summary>
/// The ranking event stream over real PostgreSQL. Publications are written straight into the publications table,
/// which is all the stream reads; the intervals are shortened through configuration so no test waits long.
/// </summary>
public sealed class RankingEventsTests(PlatformContainers platform) : IClassFixture<PlatformContainers>, IAsyncLifetime
{
    private const string EventsPath = "/v1/rankings/events";

    // Publication dates are plain data here, never compared with the clock.
    private static readonly DateOnly Latest = new(2026, 3, 20);

    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(15);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await ExecuteAsync("TRUNCATE repositories.ranking_publications").ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task TheStreamAnswersAnUncachedEventStreamThatOpensWithTheRetryHint()
    {
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();
        await using var stream = await EventStream.OpenAsync(client);

        Assert.Equal(HttpStatusCode.OK, stream.Response.StatusCode);
        Assert.Equal("text/event-stream", stream.Response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("no-store", stream.Response.Headers.CacheControl?.ToString());
        Assert.Null(stream.Response.Headers.ETag);
        Assert.Equal(["retry: 10000"], await stream.ReadFrameAsync(Generous));
    }

    [Fact]
    public async Task ANewPublicationReachesAConnectedClientWithinThePollIntervalAndTwoSeconds()
    {
        var pollInterval = TimeSpan.FromSeconds(1);
        await PublishAsync(Latest.AddDays(-1));
        await using var factory = CreateFactory(("PollInterval", pollInterval.ToString("c", CultureInfo.InvariantCulture)));
        using var client = factory.CreateClient();
        await using var stream = await EventStream.OpenAsync(client);
        Assert.Equal(["retry: 10000", "id: " + Id(Latest.AddDays(-1))], await stream.ReadFrameAsync(Generous));

        var publishedAt = new DateTimeOffset(2026, 3, 20, 4, 5, 6, TimeSpan.Zero);
        await PublishAsync(Latest, publishedAt);
        var clock = Stopwatch.StartNew();
        var received = await stream.ReadEventAsync(pollInterval + TimeSpan.FromSeconds(2));
        clock.Stop();

        // The publication the client already had when it connected is not sent again.
        Assert.Equal(Id(Latest), received.Id);
        Assert.Equal("rankings-published", received.Name);
        Assert.InRange(clock.Elapsed, TimeSpan.Zero, pollInterval + TimeSpan.FromSeconds(2));
        using var data = JsonDocument.Parse(received.Data);
        Assert.Equal(Id(Latest), data.RootElement.GetProperty("asOf").GetString());
        Assert.Equal(["day", "week", "month"], data.RootElement.GetProperty("periods").EnumerateArray().Select(static period => period.GetString()).ToArray());
        Assert.Equal(publishedAt, data.RootElement.GetProperty("publishedAt").GetDateTimeOffset());
    }

    [Fact]
    public async Task AReconnectWithLastEventIdReplaysExactlyThePublicationsMissedSince()
    {
        for (var daysAgo = 9; daysAgo >= 0; daysAgo--)
        {
            await PublishAsync(Latest.AddDays(-daysAgo));
        }

        await using var factory = CreateFactory(("HeartbeatInterval", "00:00:00.300"));
        using var client = factory.CreateClient();

        await using (var recent = await EventStream.OpenAsync(client, Id(Latest.AddDays(-3))))
        {
            Assert.Equal(["retry: 10000"], await recent.ReadFrameAsync(Generous));
            Assert.Equal(
                [Id(Latest.AddDays(-2)), Id(Latest.AddDays(-1)), Id(Latest)],
                await recent.ReadIdsUntilHeartbeatAsync(Generous));
        }

        // A client gone longer than a week gets only the seven newest.
        await using (var stale = await EventStream.OpenAsync(client, Id(Latest.AddDays(-30))))
        {
            Assert.Equal(["retry: 10000"], await stale.ReadFrameAsync(Generous));
            Assert.Equal(
                Enumerable.Range(0, 7).Select(offset => Id(Latest.AddDays(offset - 6))).ToArray(),
                await stale.ReadIdsUntilHeartbeatAsync(Generous));
        }

        await using (var current = await EventStream.OpenAsync(client, Id(Latest)))
        {
            Assert.Equal(["retry: 10000", "id: " + Id(Latest)], await current.ReadFrameAsync(Generous));
            Assert.Empty(await current.ReadIdsUntilHeartbeatAsync(Generous));
        }
    }

    [Theory]
    [InlineData("yesterday")]
    [InlineData("2026-03-17T00:00:00Z")]
    [InlineData("2026-02-30")]
    public async Task AMalformedLastEventIdIsIgnored(string lastEventId)
    {
        await PublishAsync(Latest.AddDays(-1));
        await PublishAsync(Latest);
        await using var factory = CreateFactory(("HeartbeatInterval", "00:00:00.300"));
        using var client = factory.CreateClient();
        await using var stream = await EventStream.OpenAsync(client, lastEventId);

        Assert.Equal(HttpStatusCode.OK, stream.Response.StatusCode);
        Assert.Equal(["retry: 10000", "id: " + Id(Latest)], await stream.ReadFrameAsync(Generous));
        Assert.Empty(await stream.ReadIdsUntilHeartbeatAsync(Generous));
    }

    [Fact]
    public async Task AnIdleStreamSendsKeepAliveComments()
    {
        await using var factory = CreateFactory(("HeartbeatInterval", "00:00:00.200"));
        using var client = factory.CreateClient();
        await using var stream = await EventStream.OpenAsync(client);

        Assert.Equal(["retry: 10000"], await stream.ReadFrameAsync(Generous));
        Assert.Equal([": keep-alive"], await stream.ReadFrameAsync(Generous));
        Assert.Equal([": keep-alive"], await stream.ReadFrameAsync(Generous));
    }

    [Fact]
    public async Task TheStreamCompletesWhenItsLifetimeRunsOut()
    {
        var lifetime = TimeSpan.FromSeconds(1);
        await using var factory = CreateFactory(
            ("HeartbeatInterval", "00:00:00.200"),
            ("MaxLifetime", lifetime.ToString("c", CultureInfo.InvariantCulture)));
        using var client = factory.CreateClient();
        var clock = Stopwatch.StartNew();
        await using var stream = await EventStream.OpenAsync(client);

        await stream.ReadToEndAsync(Generous);

        // Each stream ends up to a tenth early, so streams opened together do not all end together.
        Assert.InRange(clock.Elapsed, lifetime * (1 - RankingEventFormat.LifetimeJitter), Generous);
        Assert.Equal(0, factory.Services.GetRequiredService<RankingEventHub>().OpenStreams);
    }

    [Fact]
    public async Task BeyondTheConnectionCapTheStreamAnswersServiceUnavailableWithRetryAfter()
    {
        await using var factory = CreateFactory(("MaxConnections", "2"));
        using var client = factory.CreateClient();
        var hub = factory.Services.GetRequiredService<RankingEventHub>();
        var first = await EventStream.OpenAsync(client);
        await using var second = await EventStream.OpenAsync(client);
        Assert.Equal(2, hub.OpenStreams);

        using (var refused = await SendAsync(client, "text/event-stream"))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(30), refused.Headers.RetryAfter?.Delta);
            Assert.Equal(Problems.MediaType, refused.Content.Headers.ContentType?.MediaType);
            using var problem = JsonDocument.Parse(await refused.Content.ReadAsStringAsync(Token));
            Assert.Equal(503, problem.RootElement.GetProperty("status").GetInt32());
        }

        Assert.Equal(2, hub.OpenStreams);

        // A closed stream gives its slot back.
        await first.DisposeAsync();
        await WaitUntilAsync(() => hub.OpenStreams == 1);
        await using var third = await EventStream.OpenAsync(client);
        Assert.Equal(HttpStatusCode.OK, third.Response.StatusCode);
    }

    [Fact]
    public async Task StoppingTheHostCompletesOpenStreamsWithinTheStopTimeout()
    {
        var factory = CreateFactory();
        try
        {
            using var client = factory.CreateClient();
            await using var first = await EventStream.OpenAsync(client);
            await using var second = await EventStream.OpenAsync(client);
            Assert.Equal(["retry: 10000"], await first.ReadFrameAsync(Generous));
            Assert.Equal(["retry: 10000"], await second.ReadFrameAsync(Generous));
            var stopTimeout = factory.Services.GetRequiredService<IOptions<HostOptions>>().Value.ShutdownTimeout;
            var clock = Stopwatch.StartNew();

            factory.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
            await first.ReadToEndAsync(stopTimeout);
            await second.ReadToEndAsync(stopTimeout);
            await factory.DisposeAsync();

            Assert.InRange(clock.Elapsed, TimeSpan.Zero, stopTimeout);
        }
        finally
        {
            await factory.DisposeAsync();
        }
    }

    [Fact]
    public async Task AnAcceptHeaderWithoutTheEventStreamAnswersNotAcceptable()
    {
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();
        using var response = await SendAsync(client, "application/json");

        Assert.Equal(HttpStatusCode.NotAcceptable, response.StatusCode);
        Assert.Equal(Problems.MediaType, response.Content.Headers.ContentType?.MediaType);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Token));
        Assert.Equal(406, problem.RootElement.GetProperty("status").GetInt32());
        Assert.Equal(0, factory.Services.GetRequiredService<RankingEventHub>().OpenStreams);
    }

    [Theory]
    [InlineData("text/event-stream;q=0.5;q=0.9", HttpStatusCode.BadRequest)]
    [InlineData("text/event-stream;q=x", HttpStatusCode.BadRequest)]
    [InlineData("text/event-stream;q=0", HttpStatusCode.NotAcceptable)]
    [InlineData("text/event-stream;q=0, */*", HttpStatusCode.NotAcceptable)]
    [InlineData("text/event-stream;q=0, text/event-stream", HttpStatusCode.OK)]
    [InlineData("*/*", HttpStatusCode.OK)]
    [InlineData("text/*", HttpStatusCode.OK)]
    public async Task TheAcceptHeaderIsNegotiatedAsOnEveryOtherResource(string accept, HttpStatusCode expected)
    {
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();
        using var response = await SendAsync(client, accept);

        Assert.Equal(expected, response.StatusCode);
        var expectedMediaType = expected == HttpStatusCode.OK ? "text/event-stream" : Problems.MediaType;
        Assert.Equal(expectedMediaType, response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task AClientThatNeverReceivedAnEventStillGetsAPublicationCommittedWhileItReconnects()
    {
        await PublishAsync(Latest.AddDays(-1));
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();

        string announced;
        await using (var first = await EventStream.OpenAsync(client))
        {
            var opening = await first.ReadFrameAsync(Generous);
            Assert.Equal("retry: 10000", opening[0]);
            announced = Assert.Single(opening, static line => line.StartsWith("id: ", StringComparison.Ordinal))["id: ".Length..];
        }

        await PublishAsync(Latest);

        // Replayed when the watcher already read it, otherwise sent live once it does: either way within a poll.
        await using var second = await EventStream.OpenAsync(client, announced);
        Assert.Equal("retry: 10000", (await second.ReadFrameAsync(Generous))[0]);
        Assert.Equal(Id(Latest), (await second.ReadEventAsync(Generous)).Id);
    }

    [Fact]
    public async Task EveryPublicationSeenInOnePollIsSentOldestFirst()
    {
        await PublishAsync(Latest.AddDays(-3));
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();
        await using var stream = await EventStream.OpenAsync(client);
        Assert.Equal(["retry: 10000", "id: " + Id(Latest.AddDays(-3))], await stream.ReadFrameAsync(Generous));

        await ExecuteAsync(
            """
            INSERT INTO repositories.ranking_publications (id, as_of, periods, published_at)
            SELECT uuidv7(), d::date, ARRAY['day'], now()
            FROM generate_series(@first::date, @last::date, interval '1 day') AS d
            """,
            new NpgsqlParameter<DateOnly>("first", Latest.AddDays(-2)),
            new NpgsqlParameter<DateOnly>("last", Latest));

        Assert.Equal(Id(Latest.AddDays(-2)), (await stream.ReadEventAsync(Generous)).Id);
        Assert.Equal(Id(Latest.AddDays(-1)), (await stream.ReadEventAsync(Generous)).Id);
        Assert.Equal(Id(Latest), (await stream.ReadEventAsync(Generous)).Id);
    }

    [Fact]
    public async Task OpenStreamsHoldNoDatabaseConnection()
    {
        await using var factory = CreateFactory(maxPoolSize: 2);
        using var client = factory.CreateClient();
        var streams = new List<EventStream>();
        try
        {
            for (var index = 0; index < 5; index++)
            {
                var stream = await EventStream.OpenAsync(client);
                streams.Add(stream);
                Assert.Equal(["retry: 10000"], await stream.ReadFrameAsync(Generous));
            }

            // With two pooled connections, a stream that kept one would leave this read waiting for the pool.
            using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/rankings/day");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(HalNegotiation.Hal));
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            using var ranking = await client.SendAsync(request, deadline.Token);
            Assert.Equal(HttpStatusCode.NotFound, ranking.StatusCode);
            using var problem = JsonDocument.Parse(await ranking.Content.ReadAsStringAsync(Token));
            Assert.Equal(Problems.RankingNotPublishedType, problem.RootElement.GetProperty("type").GetString());
        }
        finally
        {
            foreach (var stream in streams)
            {
                await stream.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task WhileThePublicationsCannotBeReadAStreamAnswersServiceUnavailableWithinOnePoll()
    {
        var pollInterval = TimeSpan.FromSeconds(1);
        await PublishAsync(Latest);

        // Hiding the table makes every read fail, the one during start-up included, while the rest of the API starts.
        await ExecuteAsync("ALTER TABLE repositories.ranking_publications RENAME TO ranking_publications_hidden");
        WebApplicationFactory<ApiHost>? factory = null;
        try
        {
            factory = CreateFactory(("PollInterval", pollInterval.ToString("c", CultureInfo.InvariantCulture)));
            using var client = factory.CreateClient();
            var hub = factory.Services.GetRequiredService<RankingEventHub>();

            var clock = Stopwatch.StartNew();
            using (var refused = await SendAsync(client, "text/event-stream"))
            {
                clock.Stop();
                Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
                Assert.Equal(TimeSpan.FromSeconds(30), refused.Headers.RetryAfter?.Delta);
                Assert.Equal(Problems.MediaType, refused.Content.Headers.ContentType?.MediaType);
                using var problem = JsonDocument.Parse(await refused.Content.ReadAsStringAsync(Token));
                Assert.Equal(503, problem.RootElement.GetProperty("status").GetInt32());
            }

            Assert.InRange(clock.Elapsed, pollInterval, pollInterval + TimeSpan.FromSeconds(5));
            Assert.Equal(0, hub.OpenStreams);

            // Once a poll succeeds, streams open as usual.
            await ExecuteAsync("ALTER TABLE repositories.ranking_publications_hidden RENAME TO ranking_publications");
            await WaitUntilAsync(() => hub.ReadRecentAsync(CancellationToken.None).IsCompletedSuccessfully);
            await using var stream = await EventStream.OpenAsync(client);
            Assert.Equal(["retry: 10000", "id: " + Id(Latest)], await stream.ReadFrameAsync(Generous));
        }
        finally
        {
            await ExecuteAsync(
                """
                DO $$
                BEGIN
                    IF to_regclass('repositories.ranking_publications_hidden') IS NOT NULL THEN
                        ALTER TABLE repositories.ranking_publications_hidden RENAME TO ranking_publications;
                    END IF;
                END $$
                """);
            if (factory is not null)
            {
                await factory.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task AClientThatDropsTheConnectionIsNotLoggedAsAnError()
    {
        var logs = new LogSink();
        await using var factory = CreateFactory(logs: logs, live: ("HeartbeatInterval", "00:00:00.100"));
        using var client = factory.CreateClient();
        var hub = factory.Services.GetRequiredService<RankingEventHub>();
        for (var index = 0; index < 3; index++)
        {
            await using var stream = await EventStream.OpenAsync(client);
            await stream.ReadFrameAsync(Generous);
            await stream.ReadFrameAsync(Generous);
        }

        await WaitUntilAsync(() => hub.OpenStreams == 0);
        await using var later = await EventStream.OpenAsync(client);
        await later.ReadFrameAsync(Generous);

        Assert.Empty(logs.Errors);
    }

    private static string Id(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(Generous);
        while (!condition())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), deadline.Token).ConfigureAwait(false);
        }
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string accept, string? lastEventId = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, EventsPath);
        Assert.True(request.Headers.TryAddWithoutValidation("Accept", accept));
        if (lastEventId is not null)
        {
            request.Headers.TryAddWithoutValidation("Last-Event-ID", lastEventId);
        }

        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Token).ConfigureAwait(false);
    }

    private WebApplicationFactory<ApiHost> CreateFactory(params (string Key, string Value)[] live) =>
        CreateFactory(maxPoolSize: null, logs: null, live);

    private WebApplicationFactory<ApiHost> CreateFactory(
        int? maxPoolSize = null,
        LogSink? logs = null,
        params (string Key, string Value)[] live)
    {
        var settings = new Dictionary<string, string?>(platform.ConnectionSettings, StringComparer.Ordinal)
        {
            ["Repositories:Live:PollInterval"] = "00:00:00.250",
            ["Repositories:Live:HeartbeatInterval"] = "00:01:00",
            ["Repositories:Live:MaxLifetime"] = "00:10:00",
        };
        foreach (var (key, value) in live)
        {
            settings["Repositories:Live:" + key] = value;
        }

        if (maxPoolSize is { } size)
        {
            settings["ConnectionStrings:platform"] = new NpgsqlConnectionStringBuilder(platform.Postgres)
            {
                MaxPoolSize = size,
            }.ConnectionString;
        }

        return new WebApplicationFactory<ApiHost>().WithWebHostBuilder(host =>
        {
            host.UseEnvironment("Development");
            host.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
            if (logs is not null)
            {
                host.ConfigureLogging(logging => logging.AddProvider(logs));
            }
        });
    }

    private Task PublishAsync(DateOnly asOf, DateTimeOffset? publishedAt = null) =>
        ExecuteAsync(
            """
            INSERT INTO repositories.ranking_publications (id, as_of, periods, published_at)
            VALUES (@id, @asOf, ARRAY['day', 'week', 'month'], @publishedAt)
            """,
            new NpgsqlParameter<Guid>("id", Guid.CreateVersion7()),
            new NpgsqlParameter<DateOnly>("asOf", asOf),
            new NpgsqlParameter<DateTimeOffset>(
                "publishedAt",
                publishedAt ?? new DateTimeOffset(asOf.ToDateTime(new TimeOnly(2, 0)), TimeSpan.Zero)));

    private async Task ExecuteAsync(string sql, params NpgsqlParameter[] parameters)
    {
        var dataSource = NpgsqlDataSource.Create(platform.Postgres);
        await using (dataSource.ConfigureAwait(false))
        {
            var command = dataSource.CreateCommand(sql);
            await using (command.ConfigureAwait(false))
            {
                command.Parameters.AddRange(parameters);
                await command.ExecuteNonQueryAsync(Token).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Keeps every log entry at error level or above.</summary>
    private sealed class LogSink : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> _errors = new();

        public IReadOnlyCollection<string> Errors => _errors;

        public ILogger CreateLogger(string categoryName) => new Sink(categoryName, _errors);

        public void Dispose()
        {
        }

        private sealed class Sink(string category, ConcurrentQueue<string> errors) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel))
                {
                    errors.Enqueue($"{category}: {formatter(state, exception)} {exception}");
                }
            }
        }
    }

    private sealed record ReceivedEvent(string? Id, string? Name, string Data);

    /// <summary>A client end of the stream that reads one frame, up to its blank line, at a time.</summary>
    private sealed class EventStream : IAsyncDisposable
    {
        private readonly StreamReader _reader;

        private EventStream(HttpResponseMessage response, StreamReader reader)
        {
            Response = response;
            _reader = reader;
        }

        public HttpResponseMessage Response { get; }

        public static async Task<EventStream> OpenAsync(HttpClient client, string? lastEventId = null)
        {
            var response = await SendAsync(client, "text/event-stream", lastEventId).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadAsStreamAsync(Token).ConfigureAwait(false);
            return new EventStream(response, new StreamReader(body));
        }

        /// <summary>The lines of the next frame; the stream must not end first.</summary>
        public async Task<string[]> ReadFrameAsync(TimeSpan within)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
            deadline.CancelAfter(within);
            var lines = new List<string>();
            while (true)
            {
                var line = await _reader.ReadLineAsync(deadline.Token).ConfigureAwait(false);
                if (line is null)
                {
                    Assert.Fail($"The stream ended after {lines.Count} line(s) of an unfinished frame.");
                }

                if (line.Length == 0)
                {
                    return [.. lines];
                }

                lines.Add(line);
            }
        }

        /// <summary>The next event, skipping keep-alive comments.</summary>
        public async Task<ReceivedEvent> ReadEventAsync(TimeSpan within)
        {
            var clock = Stopwatch.StartNew();
            while (true)
            {
                var remaining = within - clock.Elapsed;
                var frame = await ReadFrameAsync(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero).ConfigureAwait(false);
                if (frame.All(static line => line.StartsWith(':')))
                {
                    continue;
                }

                return new ReceivedEvent(
                    Field(frame, "id"),
                    Field(frame, "event"),
                    Field(frame, "data") ?? throw new InvalidOperationException("An event without data was received."));
            }
        }

        /// <summary>The IDs of the events sent before the first keep-alive comment.</summary>
        public async Task<string?[]> ReadIdsUntilHeartbeatAsync(TimeSpan within)
        {
            var ids = new List<string?>();
            while (true)
            {
                var frame = await ReadFrameAsync(within).ConfigureAwait(false);
                if (frame is [": keep-alive"])
                {
                    return [.. ids];
                }

                Assert.Equal("rankings-published", Field(frame, "event"));
                ids.Add(Field(frame, "id"));
            }
        }

        public async Task ReadToEndAsync(TimeSpan within)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
            deadline.CancelAfter(within);
            while (await _reader.ReadLineAsync(deadline.Token).ConfigureAwait(false) is not null)
            {
            }
        }

        public ValueTask DisposeAsync()
        {
            _reader.Dispose();
            Response.Dispose();
            return ValueTask.CompletedTask;
        }

        private static string? Field(string[] frame, string name) =>
            frame.Where(line => line.StartsWith(name + ": ", StringComparison.Ordinal))
                .Select(line => line[(name.Length + 2)..])
                .SingleOrDefault();
    }
}
