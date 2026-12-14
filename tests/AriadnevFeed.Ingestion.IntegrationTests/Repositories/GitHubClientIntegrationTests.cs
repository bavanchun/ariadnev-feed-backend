using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using AriadnevFeed.Application.Repositories;
using AriadnevFeed.Domain.Repositories;
using AriadnevFeed.Infrastructure.Repositories;
using AriadnevFeed.Ingestion.IntegrationTests.Feed;
using AriadnevFeed.Tests.GitHubStandIn;
using AriadnevFeed.Tests.Support;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace AriadnevFeed.Ingestion.IntegrationTests.Repositories;

public sealed class GitHubClientIntegrationTests(PlatformContainers platform) : IClassFixture<PlatformContainers>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task NodesAreReadInBatchesOfOneHundredAndMappedInTheOrderAsked()
    {
        await using var standIn = await GitHubStandInServer.StartAsync(cancellationToken: Token);
        await using var client = Client.Create(standIn);
        var renamed = RepositoryFixtures.Renamed;
        var asked = Enumerable.Range(0, 147)
            .Select(index => new GitHubNodeReference(RepositoryFixtures.All[index % RepositoryFixtures.All.Count].NodeId))
            .Append(new GitHubNodeReference(RepositoryFixtures.MissingNodeId))
            .Append(new GitHubNodeReference(renamed.NodeId, Name(renamed.PreviousFullName!)))
            .Append(new GitHubNodeReference(renamed.NodeId, Name(renamed.FullName.ToUpperInvariant())))
            .ToArray();

        var outcomes = await client.Reader.ReadByNodeIdsAsync(asked, Token);

        Assert.Equal(2, standIn.State.ApiRequests.Count);
        Assert.Equal(150, outcomes.Count);
        Assert.Equal(
            asked.Take(147).Select(reference => reference.NodeId),
            outcomes.Take(147).Select(outcome => outcome.Repository!.NodeId),
            StringComparer.Ordinal);
        Assert.Equal(GitHubReadStatus.Missing, outcomes[147].Status);
        Assert.Null(outcomes[147].Repository);
        Assert.Equal(GitHubReadStatus.Renamed, outcomes[148].Status);
        Assert.Equal(renamed.FullName, outcomes[148].Repository!.Metadata.FullName.ToString());
        // A change of letter case is not a rename.
        Assert.Equal(GitHubReadStatus.Found, outcomes[149].Status);

        AssertMatches(RepositoryFixtures.All[0], outcomes[0].Repository!);
    }

    [Fact]
    public async Task NamesAreResolvedInBatchesOfFiftyAndFollowARename()
    {
        await using var standIn = await GitHubStandInServer.StartAsync(cancellationToken: Token);
        await using var client = Client.Create(standIn);
        var renamed = RepositoryFixtures.Renamed;
        var asked = Enumerable.Range(0, 58)
            .Select(index => Name(RepositoryFixtures.All[index % RepositoryFixtures.All.Count].Owner + "/" +
                                  RepositoryFixtures.All[index % RepositoryFixtures.All.Count].Name))
            .Select(name => string.Equals(name.Key, Name(renamed.FullName).Key, StringComparison.Ordinal) ? Name(renamed.PreviousFullName!) : name)
            .Append(Name("standin-labs/nothing-here"))
            .Append(Name(renamed.PreviousFullName!))
            .ToArray();

        var outcomes = await client.Reader.ResolveByNamesAsync(asked, Token);

        Assert.Equal(2, standIn.State.ApiRequests.Count);
        Assert.Equal(60, outcomes.Count);
        Assert.Equal(GitHubReadStatus.Found, outcomes[0].Status);
        AssertMatches(RepositoryFixtures.All[0], outcomes[0].Repository!);
        Assert.Equal(GitHubReadStatus.Missing, outcomes[58].Status);
        Assert.Equal(GitHubReadStatus.Renamed, outcomes[59].Status);
        Assert.Equal(renamed.NodeId, outcomes[59].Repository!.NodeId);
    }

    [Fact]
    public async Task SearchReturnsTheRequestedPageMostStarsFirst()
    {
        await using var standIn = await GitHubStandInServer.StartAsync(cancellationToken: Token);
        await using var client = Client.Create(standIn);

        var first = await client.Reader.SearchAsync("stars:>=500 pushed:>=2026-12-07", 1, Token);
        var second = await client.Reader.SearchAsync("stars:>=500 pushed:>=2026-12-07", 2, Token);

        Assert.Equal(RepositoryFixtures.All.Count, first.TotalCount);
        Assert.False(first.IncompleteResults);
        Assert.Equal(
            RepositoryFixtures.All.OrderByDescending(repository => repository.Stars).Select(repository => repository.NodeId),
            first.Repositories.Select(repository => repository.NodeId),
            StringComparer.Ordinal);
        Assert.Empty(second.Repositories);
        AssertMatches(RepositoryFixtures.All[0], first.Repositories[0]);

        var request = standIn.State.ApiRequests[0];
        Assert.Equal(
            "/search/repositories?q=stars%3A%3E%3D500%20pushed%3A%3E%3D2026-12-07&sort=stars&order=desc&per_page=100&page=1",
            request.PathAndQuery);
        Assert.StartsWith("AriadnevFeed/", request.UserAgent, StringComparison.Ordinal);
        Assert.EndsWith("(+https://feed.ariadnev.com)", request.UserAgent, StringComparison.Ordinal);
        Assert.Equal("2026-03-10", request.ApiVersion);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.Reader.SearchAsync("stars:>1", 11, Token));
    }

    [Fact]
    public async Task QueriesStopAtThePointReserveAndResumeWhenTheWindowResets()
    {
        await using var standIn = await GitHubStandInServer.StartAsync(cancellationToken: Token);
        await using var client = Client.Create(standIn);
        standIn.State.PointsRemaining = 502;
        standIn.State.RateLimitResetAt = client.Clock.GetUtcNow().AddMinutes(30);
        GitHubNodeReference[] asked = [new(RepositoryFixtures.All[0].NodeId)];

        // Leaves 501 points, so one more query still keeps the reserve of 500.
        await client.Reader.ReadByNodeIdsAsync(asked, Token);
        await client.Reader.ReadByNodeIdsAsync(asked, Token);
        Assert.Empty(client.Clock.Waits);

        var outcomes = await client.Reader.ReadByNodeIdsAsync(asked, Token);

        Assert.Equal(TimeSpan.FromMinutes(30), Assert.Single(client.Clock.Waits));
        Assert.Equal(3, standIn.State.ApiRequests.Count);
        Assert.Equal(GitHubReadStatus.Found, Assert.Single(outcomes).Status);
    }

    [Theory]
    [InlineData(7, 7)]
    [InlineData(null, 60)]
    public async Task ASecondaryLimitIsWaitedOutAsToldOrForAMinute(int? retryAfterSeconds, int expectedWaitSeconds)
    {
        await using var standIn = await GitHubStandInServer.StartAsync(cancellationToken: Token);
        await using var client = Client.Create(standIn);
        standIn.State.LimitNextRequest(retryAfterSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null);

        var page = await client.Reader.SearchAsync("stars:>1", 1, Token);

        Assert.NotEmpty(page.Repositories);
        Assert.Equal(TimeSpan.FromSeconds(expectedWaitSeconds), Assert.Single(client.Clock.Waits));
        Assert.Equal(2, standIn.State.ApiRequests.Count);
    }

    [Fact]
    public async Task OnlyOneRequestIsEverInFlight()
    {
        await using var standIn = await GitHubStandInServer.StartAsync(cancellationToken: Token);
        await using var client = Client.Create(standIn);
        standIn.State.ApiResponseDelay = TimeSpan.FromMilliseconds(100);

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => client.Services
            .GetRequiredService<IGitHubRepositoryReader>()
            .SearchAsync("stars:>1", 1, Token)));

        Assert.Equal(4, standIn.State.ApiRequests.Count);
        Assert.Equal(1, standIn.State.MostRequestsInFlight);
    }

    [Fact]
    public async Task ALoopbackAddressIsRefusedUnlessPrivateAddressesAreAllowed()
    {
        await using var standIn = await GitHubStandInServer.StartAsync(cancellationToken: Token);
        await using var client = Client.Create(standIn, ("Repositories:GitHub:AllowPrivateAddresses", "false"));

        var failure = await Assert.ThrowsAsync<GitHubReadException>(() => client.Reader.SearchAsync("stars:>1", 1, Token));

        Assert.Equal(GitHubFailure.BlockedAddress, failure.Failure);
        Assert.Empty(standIn.State.ApiRequests);
    }

    [Fact]
    public async Task AnAnswerLargerThanTheCapIsRefused()
    {
        await using var standIn = await GitHubStandInServer.StartAsync(cancellationToken: Token);
        await using var client = Client.Create(standIn, ("Repositories:GitHub:MaxResponseBytes", "1024"));

        var failure = await Assert.ThrowsAsync<GitHubReadException>(() => client.Reader.SearchAsync("stars:>1", 1, Token));

        Assert.Equal(GitHubFailure.ResponseTooLarge, failure.Failure);
    }

    [Fact]
    public async Task ARefusedTokenFailsAtOnceWithOnlyTheKindAndStatus()
    {
        const string refused = "refused-development-value";
        await using var standIn = await GitHubStandInServer.StartAsync(cancellationToken: Token);
        await using var client = Client.Create(standIn, ("Repositories:GitHub:Token", refused));

        var failure = await Assert.ThrowsAsync<GitHubReadException>(() => client.Reader.SearchAsync("stars:>1", 1, Token));

        Assert.Equal(GitHubFailure.Unauthorized, failure.Failure);
        Assert.Equal(401, failure.StatusCode);
        Assert.Equal("GitHub request failed: Unauthorized (HTTP 401).", failure.Message);
        Assert.DoesNotContain(refused, failure.ToString(), StringComparison.Ordinal);
        Assert.Single(standIn.State.ApiRequests);
    }

    [Theory]
    [InlineData("""{"data":{"nodes":[],"rateLimit":{"cost":1,"remaining":4999,"resetAt":"2030-01-01T00:00:00Z"}}}""")]
    [InlineData("""{"data":{"nodes":[{"id":1}],"rateLimit":{"cost":1,"remaining":4999,"resetAt":"2030-01-01T00:00:00Z"}}}""")]
    [InlineData("""{"errors":[{"message":"Something went wrong."}]}""")]
    [InlineData("not json")]
    public async Task AnUnreadableAnswerFailsTheRequestAndDecidesNothing(string answer)
    {
        await using var standIn = await GitHubStandInServer.StartAsync(cancellationToken: Token);
        await using var client = Client.Create(standIn);
        standIn.State.GraphQlAnswer = answer;

        var failure = await Assert.ThrowsAsync<GitHubReadException>(() =>
            client.Reader.ReadByNodeIdsAsync([new(RepositoryFixtures.All[0].NodeId)], Token));

        Assert.Equal(GitHubFailure.InvalidResponse, failure.Failure);
    }

    [Fact]
    public async Task ANodeWithAnyOtherErrorIsNotTakenForMissing()
    {
        await using var standIn = await GitHubStandInServer.StartAsync(cancellationToken: Token);
        await using var client = Client.Create(standIn);
        standIn.State.GraphQlAnswer =
            """{"data":{"nodes":[null,null],"rateLimit":{"cost":1,"remaining":4999,"resetAt":"2030-01-01T00:00:00Z"}},"errors":[{"type":"FORBIDDEN","path":["nodes",0]}]}""";

        var outcomes = await client.Reader.ReadByNodeIdsAsync([new("first"), new("second")], Token);

        Assert.All(outcomes, outcome => Assert.Equal(GitHubReadStatus.Unavailable, outcome.Status));
    }

    [Fact]
    public async Task DaysLeftOnTheTokenAreReportedFromTheExpiryHeader()
    {
        await using var standIn = await GitHubStandInServer.StartAsync(cancellationToken: Token);
        await using var client = Client.Create(standIn);
        standIn.State.TokenExpiration = client.Clock.GetUtcNow().AddDays(10)
            .ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
        var days = new ConcurrentQueue<double>();
        using var meters = new MeterListener();
        meters.InstrumentPublished = (instrument, listener) =>
        {
            if (string.Equals(instrument.Name, "ariadnevfeed.repositories.github.token_expires_in_days", StringComparison.Ordinal))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meters.SetMeasurementEventCallback<double>((_, value, _, _) => days.Enqueue(value));
        meters.Start();

        await client.Reader.SearchAsync("stars:>1", 1, Token);

        Assert.Equal(10, Assert.Single(days), precision: 3);
    }

    [Fact]
    public async Task TheTokenNeverReachesLogsOrSpans()
    {
        await using var standIn = await GitHubStandInServer.StartAsync(cancellationToken: Token);
        var token = standIn.State.ApiToken;
        var logs = new CapturingLoggerProvider();
        var spans = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = static _ => true,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = spans.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);

        var settings = new Dictionary<string, string?>(platform.ConnectionSettings, StringComparer.Ordinal);
        foreach (var (key, value) in Client.Settings(standIn))
        {
            settings[key] = value;
        }

        await using var host = IngestionHost.Build(["--environment", Environments.Development], app =>
        {
            app.Configuration.AddInMemoryCollection(settings);
            app.WebHost.UseUrls("http://127.0.0.1:0");
            app.Services.DisableBackgroundPolling();
            app.Logging.SetMinimumLevel(LogLevel.Trace);
            app.Logging.AddProvider(logs);
            app.Logging.AddFilter<CapturingLoggerProvider>(static (_, _) => true);
        });
        await host.StartAsync(Token);
        var reader = host.Services.GetRequiredService<IGitHubRepositoryReader>();

        await reader.ReadByNodeIdsAsync([new(RepositoryFixtures.All[0].NodeId)], Token);
        await reader.ResolveByNamesAsync([Name(RepositoryFixtures.Renamed.FullName)], Token);
        await reader.SearchAsync("stars:>1", 1, Token);
        standIn.State.ApiToken = "rotated-development-value";
        var failure = await Assert.ThrowsAsync<GitHubReadException>(() => reader.SearchAsync("stars:>1", 1, Token));
        await host.StopAsync(Token);

        // Header lines are logged at trace level, so their absence of the value is a real check.
        Assert.Contains(logs.Lines, line => line.Contains("Authorization", StringComparison.Ordinal));
        Assert.Contains(spans, span => string.Equals(span.Source.Name, "System.Net.Http", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Lines, line => line.Contains(token, StringComparison.Ordinal));
        Assert.DoesNotContain(
            spans.SelectMany(span => span.TagObjects
                .Concat(span.Events.SelectMany(spanEvent => spanEvent.Tags))
                .Select(tag => Convert.ToString(tag.Value, CultureInfo.InvariantCulture))
                .Append(span.DisplayName)
                .Append(span.StatusDescription)),
            value => value?.Contains(token, StringComparison.Ordinal) == true);
        Assert.DoesNotContain(token, failure.ToString(), StringComparison.Ordinal);
    }

    private static RepositoryFullName Name(string fullName)
    {
        var parts = fullName.Split('/');
        return RepositoryFullName.Create(parts[0], parts[1]);
    }

    private static void AssertMatches(StandInRepository expected, GitHubRepositoryData actual)
    {
        Assert.Equal(expected.NodeId, actual.NodeId);
        Assert.Equal(expected.FullName, actual.Metadata.FullName.ToString());
        Assert.Equal(expected.Description, actual.Metadata.Description);
        Assert.Equal(expected.Language, actual.Metadata.PrimaryLanguage);
        Assert.Equal(expected.Topics, actual.Metadata.Topics);
        Assert.Equal(expected.Licence, actual.Metadata.LicenceSpdx);
        Assert.Equal(expected.Homepage, actual.Metadata.Homepage);
        Assert.Equal(expected.Fork, actual.Metadata.IsFork);
        Assert.Equal(expected.Archived, actual.Metadata.IsArchived);
        Assert.Equal(expected.Stars, actual.Metadata.Stars);
        Assert.Equal(expected.Forks, actual.Metadata.Forks);
        Assert.Equal(expected.CreatedAt, actual.Metadata.GitHubCreatedAt);
        Assert.Equal(expected.Disabled, actual.IsDisabled);
        Assert.Equal(expected.Mirror is not null, actual.IsMirror);
    }

    /// <summary>The client as the Ingestion host registers it, on a clock that skips every wait.</summary>
    private sealed class Client(ServiceProvider services, SkippingClock clock) : IAsyncDisposable
    {
        public ServiceProvider Services => services;

        public SkippingClock Clock => clock;

        public IGitHubRepositoryReader Reader { get; } = services.GetRequiredService<IGitHubRepositoryReader>();

        public static Dictionary<string, string?> Settings(GitHubStandInServer standIn) => new(StringComparer.Ordinal)
        {
            ["Repositories:GitHub:ApiBaseUrl"] = standIn.BaseUri.ToString(),
            ["Repositories:GitHub:Token"] = standIn.State.ApiToken,
            ["Repositories:GitHub:AllowPrivateAddresses"] = "true",
        };

        public static Client Create(GitHubStandInServer standIn, params (string Key, string Value)[] overrides)
        {
            var settings = Settings(standIn);
            foreach (var (key, value) in overrides)
            {
                settings[key] = value;
            }

            var clock = new SkippingClock();
            var collection = new ServiceCollection();
            collection.AddLogging();
            collection.AddSingleton<TimeProvider>(clock);
            collection.AddSingleton<IHostEnvironment>(new DevelopmentEnvironment());
            collection.AddRepositoriesGitHubClient(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
            return new Client(collection.BuildServiceProvider(), clock);
        }

        public ValueTask DisposeAsync() => services.DisposeAsync();
    }

    private sealed class SkippingClock : TimeProvider
    {
        private readonly ConcurrentQueue<TimeSpan> _waits = new();
        private DateTimeOffset _now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        public IReadOnlyList<TimeSpan> Waits => _waits.ToArray();

        public override DateTimeOffset GetUtcNow() => _now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _waits.Enqueue(dueTime);
            _now += dueTime;
            return System.CreateTimer(callback, state, TimeSpan.Zero, period);
        }
    }

    private sealed class DevelopmentEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;

        public string ApplicationName { get; set; } = "tests";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> _lines = new();

        public IReadOnlyList<string> Lines => _lines.ToArray();

        public ILogger CreateLogger(string categoryName) => new Capture(_lines, categoryName);

        public void Dispose()
        {
        }

        private sealed class Capture(ConcurrentQueue<string> lines, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull
            {
                lines.Enqueue($"{category} scope {Describe(state)}");
                return null;
            }

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                lines.Enqueue($"{category} {formatter(state, exception)} {Describe(state)} {exception}");

            private static string Describe<TState>(TState state) =>
                state is IEnumerable<KeyValuePair<string, object?>> values
                    ? string.Join(' ', values.Select(pair => $"{pair.Key}={pair.Value}"))
                    : state?.ToString() ?? string.Empty;
        }
    }
}
