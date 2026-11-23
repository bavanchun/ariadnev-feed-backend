namespace AriadnevFeed.Application.Identity;

public sealed class LinkGitHubAccountValidator : ICommandValidator<LinkGitHubAccount>
{
    public const int MaxLoginLength = 39;
    public const int MaxNameLength = 255;

    public void Validate(LinkGitHubAccount command)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (command.GitHubId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(command), command.GitHubId, "GitHub account identifier must be positive.");
        }

        if (string.IsNullOrWhiteSpace(command.Login))
        {
            throw new ArgumentException("GitHub login is required.", nameof(command));
        }

        var trimmedLogin = command.Login.Trim();
        if (trimmedLogin.Length > MaxLoginLength)
        {
            throw new ArgumentException($"GitHub login must be at most {MaxLoginLength} characters.", nameof(command));
        }

        if (command.Name is not null && command.Name.Trim().Length > MaxNameLength)
        {
            throw new ArgumentException($"Display name must be at most {MaxNameLength} characters.", nameof(command));
        }
    }
}
