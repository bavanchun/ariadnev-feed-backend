namespace AriadnevFeed.Application.Repositories;

/// <summary>
/// A request to GitHub failed as a whole. The message holds only the kind of failure and the status code,
/// never a header or a body, so it is safe to log and to store with a job run.
/// </summary>
public sealed class GitHubReadException : Exception
{
    public GitHubReadException()
        : this(GitHubFailure.Transport)
    {
    }

    public GitHubReadException(string message)
        : base(message)
    {
        Failure = GitHubFailure.Transport;
    }

    public GitHubReadException(string message, Exception innerException)
        : base(message, innerException)
    {
        Failure = GitHubFailure.Transport;
    }

    public GitHubReadException(GitHubFailure failure, int? statusCode = null)
        : base(Describe(failure, statusCode))
    {
        Failure = failure;
        StatusCode = statusCode;
    }

    public GitHubFailure Failure { get; }

    public int? StatusCode { get; }

    private static string Describe(GitHubFailure failure, int? statusCode) =>
        statusCode is { } status
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"GitHub request failed: {failure} (HTTP {status}).")
            : $"GitHub request failed: {failure}.";
}
