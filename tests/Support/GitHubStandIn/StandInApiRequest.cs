namespace AriadnevFeed.Tests.GitHubStandIn;

/// <summary>One request the repository APIs received, without its credential.</summary>
public sealed record StandInApiRequest(string PathAndQuery, string UserAgent, string ApiVersion);
