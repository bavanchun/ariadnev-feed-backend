namespace AriadnevFeed.Infrastructure.Repositories;

/// <summary>How the API host streams ranking publications to connected clients.</summary>
public sealed class RepositoryLiveOptions
{
    public const string SectionName = "Repositories:Live";

    /// <summary>How often each API instance looks for a new publication, whatever the number of streams.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>How often an idle stream sends a comment, well inside the proxy read timeout.</summary>
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>How long a stream stays open before it completes and the client reconnects.</summary>
    public TimeSpan MaxLifetime { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>The most streams one API instance holds open at once.</summary>
    public int MaxConnections { get; set; } = 1000;
}
