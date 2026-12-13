using AriadnevFeed.Application.Identity;
using AriadnevFeed.Domain.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AriadnevFeed.Application.Tests.Identity;

public sealed class LinkGitHubAccountTests
{
    [Fact]
    public async Task CreatesThenUpdatesAccountIdempotentlyWithSameGitHubId()
    {
        var token = TestContext.Current.CancellationToken;
        var accounts = new InMemoryUserAccounts();
        using var provider = CreateServiceProvider(accounts);
        using var scope = provider.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<Dispatcher>();

        var firstSignIn = new DateTimeOffset(2026, 11, 23, 8, 0, 0, TimeSpan.Zero);
        await dispatcher.SendAsync(
            new LinkGitHubAccount(
                42001,
                "octocat",
                "The Octocat",
                "https://avatars.githubusercontent.com/u/42001?v=4",
                firstSignIn),
            token);

        var created = await dispatcher.QueryAsync<GetUserByGitHubId, UserSummary?>(new GetUserByGitHubId(42001), token);
        Assert.NotNull(created);
        Assert.Equal("octocat", created.GitHubLogin);
        Assert.Equal("The Octocat", created.DisplayName);
        Assert.Equal("https://avatars.githubusercontent.com/u/42001?v=4", created.AvatarUrl);

        var secondSignIn = firstSignIn.AddHours(2);
        await dispatcher.SendAsync(
            new LinkGitHubAccount(
                42001,
                "octocat-renamed",
                null,
                "https://avatars.githubusercontent.com/u/42001?v=5",
                secondSignIn),
            token);

        var updated = await dispatcher.QueryAsync<GetUserByGitHubId, UserSummary?>(new GetUserByGitHubId(42001), token);
        Assert.NotNull(updated);
        Assert.Equal(created.Id, updated.Id);
        Assert.Equal(1, accounts.Count);
        Assert.Equal("octocat-renamed", updated.GitHubLogin);
        Assert.Equal("octocat-renamed", updated.DisplayName);
        Assert.Equal("https://avatars.githubusercontent.com/u/42001?v=5", updated.AvatarUrl);

        var current = await dispatcher.QueryAsync<GetCurrentUser, CurrentUserView?>(new GetCurrentUser(created.Id), token);
        Assert.NotNull(current);
        Assert.Equal(created.Id, current.Id);
        Assert.Equal("octocat-renamed", current.GitHubLogin);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-7)]
    public async Task RejectsNonPositiveGitHubId(long gitHubId)
    {
        var token = TestContext.Current.CancellationToken;
        using var provider = CreateServiceProvider(new InMemoryUserAccounts());
        using var scope = provider.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<Dispatcher>();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            dispatcher.SendAsync(
                new LinkGitHubAccount(gitHubId, "octocat", "Octocat", null, DateTimeOffset.UtcNow),
                token));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task RejectsEmptyLogin(string login)
    {
        var token = TestContext.Current.CancellationToken;
        using var provider = CreateServiceProvider(new InMemoryUserAccounts());
        using var scope = provider.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<Dispatcher>();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            dispatcher.SendAsync(
                new LinkGitHubAccount(100, login, "Octocat", null, DateTimeOffset.UtcNow),
                token));
    }

    [Fact]
    public async Task EnforcesLoginAndNameLengthLimits()
    {
        var token = TestContext.Current.CancellationToken;
        var accounts = new InMemoryUserAccounts();
        using var provider = CreateServiceProvider(accounts);
        using var scope = provider.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<Dispatcher>();

        var maxLogin = new string('a', LinkGitHubAccountValidator.MaxLoginLength);
        var maxName = new string('b', LinkGitHubAccountValidator.MaxNameLength);
        await dispatcher.SendAsync(
            new LinkGitHubAccount(101, maxLogin, maxName, null, DateTimeOffset.UtcNow),
            token);
        Assert.Equal(1, accounts.Count);

        var overLogin = new string('a', LinkGitHubAccountValidator.MaxLoginLength + 1);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            dispatcher.SendAsync(
                new LinkGitHubAccount(102, overLogin, "Name", null, DateTimeOffset.UtcNow),
                token));

        var overName = new string('b', LinkGitHubAccountValidator.MaxNameLength + 1);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            dispatcher.SendAsync(
                new LinkGitHubAccount(103, "valid-login", overName, null, DateTimeOffset.UtcNow),
                token));
    }

    [Theory]
    [InlineData("https://avatars.githubusercontent.com/u/1?v=4", "https://avatars.githubusercontent.com/u/1?v=4")]
    [InlineData("  https://avatars.githubusercontent.com/u/99  ", "https://avatars.githubusercontent.com/u/99")]
    [InlineData("http://avatars.githubusercontent.com/u/1", null)]
    [InlineData("https://evil.example/avatars.githubusercontent.com/u/1", null)]
    [InlineData("https://avatars.githubusercontent.com.evil.example/u/1", null)]
    [InlineData("https://avatars.githubusercontent.com:8443/u/1", null)]
    [InlineData("https://user:pass@avatars.githubusercontent.com/u/1", null)]
    [InlineData("/u/1", null)]
    [InlineData("javascript:alert(1)", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public async Task SanitizesAvatarUrlAgainstHostAllowList(string? inputAvatar, string? expectedAvatar)
    {
        var token = TestContext.Current.CancellationToken;
        var accounts = new InMemoryUserAccounts();
        using var provider = CreateServiceProvider(accounts);
        using var scope = provider.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<Dispatcher>();

        await dispatcher.SendAsync(
            new LinkGitHubAccount(200, "member", "Member", inputAvatar, DateTimeOffset.UtcNow),
            token);

        var stored = await dispatcher.QueryAsync<GetUserByGitHubId, UserSummary?>(new GetUserByGitHubId(200), token);
        Assert.NotNull(stored);
        Assert.Equal(expectedAvatar, stored.AvatarUrl);
    }

    private static ServiceProvider CreateServiceProvider(InMemoryUserAccounts accounts) =>
        new ServiceCollection()
            .AddSingleton<IUserAccounts>(accounts)
            .AddScoped<ICommandTransaction, NoOpTransaction>()
            .AddScoped<ICommandValidator<LinkGitHubAccount>, LinkGitHubAccountValidator>()
            .AddSingleton<ILogger<LinkGitHubAccountHandler>>(NullLogger<LinkGitHubAccountHandler>.Instance)
            .AddSingleton<ILogger<GetUserByGitHubIdHandler>>(NullLogger<GetUserByGitHubIdHandler>.Instance)
            .AddSingleton<ILogger<GetCurrentUserHandler>>(NullLogger<GetCurrentUserHandler>.Instance)
            .AddDispatcher()
            .AddCommand<LinkGitHubAccount, LinkGitHubAccountHandler>()
            .AddQuery<GetUserByGitHubId, UserSummary?, GetUserByGitHubIdHandler>()
            .AddQuery<GetCurrentUser, CurrentUserView?, GetCurrentUserHandler>()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

    private sealed class NoOpTransaction : ICommandTransaction
    {
        public Task ExecuteAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken) =>
            action(cancellationToken);
    }

    private sealed class InMemoryUserAccounts : IUserAccounts
    {
        private readonly Dictionary<long, UserSummary> _byGitHubId = [];

        public int Count => _byGitHubId.Count;

        public Task LinkGitHubAccountAsync(GitHubAccountProfile profile, CancellationToken cancellationToken)
        {
            if (_byGitHubId.TryGetValue(profile.AccountId.Value, out var existing))
            {
                _byGitHubId[profile.AccountId.Value] = existing with
                {
                    DisplayName = profile.DisplayName,
                    GitHubLogin = profile.Login,
                    AvatarUrl = profile.AvatarUrl,
                };
            }
            else
            {
                _byGitHubId[profile.AccountId.Value] = new UserSummary(
                    Guid.CreateVersion7(profile.SignedInAt),
                    profile.DisplayName,
                    profile.Login,
                    profile.AvatarUrl);
            }

            return Task.CompletedTask;
        }

        public Task<UserSummary?> FindByGitHubIdAsync(GitHubAccountId accountId, CancellationToken cancellationToken) =>
            Task.FromResult(_byGitHubId.GetValueOrDefault(accountId.Value));

        public Task<CurrentUserView?> FindCurrentUserAsync(Guid userId, CancellationToken cancellationToken)
        {
            var match = _byGitHubId.Values.FirstOrDefault(user => user.Id == userId);
            return Task.FromResult(match is null
                ? null
                : new CurrentUserView(match.Id, match.DisplayName, match.GitHubLogin, match.AvatarUrl, []));
        }
    }
}
