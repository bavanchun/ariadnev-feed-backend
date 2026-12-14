using AriadnevFeed.Tests.GitHubStandIn;

var builder = WebApplication.CreateBuilder(args);
var state = new GitHubStandInState
{
    ExpectedClientId = builder.Configuration["GitHubStandIn:ClientId"],
    ExpectedClientSecret = builder.Configuration["GitHubStandIn:ClientSecret"],
    OfferAdmin = builder.Configuration.GetValue<bool>("GitHubStandIn:OfferAdmin"),
};

if (builder.Configuration["GitHubStandIn:ApiToken"] is { Length: > 0 } apiToken)
{
    state.ApiToken = apiToken;
}

var app = builder.Build();
app.MapGitHubStandIn(state);
await app.RunAsync().ConfigureAwait(false);
