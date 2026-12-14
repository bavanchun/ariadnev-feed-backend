using System.Text.RegularExpressions;

namespace AriadnevFeed.Domain.Repositories;

/// <summary>A GitHub <c>owner/name</c> pair. GitHub compares names without regard to case, so lookups use <see cref="Key"/>.</summary>
public sealed partial record RepositoryFullName
{
    private RepositoryFullName(string owner, string name)
    {
        Owner = owner;
        Name = name;
        // Both parts are ASCII once validated, and lower case is the stored key form.
#pragma warning disable CA1308
        Key = $"{owner}/{name}".ToLowerInvariant();
#pragma warning restore CA1308
    }

    public string Owner { get; }
    public string Name { get; }
    public string Key { get; }

    public static bool TryCreate(string? owner, string? name, out RepositoryFullName? fullName)
    {
        fullName = owner is not null && name is not null && IsValidOwner(owner) && IsValidName(name)
            ? new RepositoryFullName(owner, name)
            : null;
        return fullName is not null;
    }

    public static RepositoryFullName Create(string owner, string name)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(name);
        if (!IsValidOwner(owner))
        {
            throw new ArgumentException("Repository owner is not a valid GitHub account name.", nameof(owner));
        }

        if (!IsValidName(name))
        {
            throw new ArgumentException("Repository name is not a valid GitHub repository name.", nameof(name));
        }

        return new RepositoryFullName(owner, name);
    }

    public override string ToString() => $"{Owner}/{Name}";

    private static bool IsValidOwner(string owner) => OwnerPattern().IsMatch(owner);

    // "." and ".." fit the character set but are path segments, not repository names.
    private static bool IsValidName(string name) => name is not ("." or "..") && NamePattern().IsMatch(name);

    [GeneratedRegex(@"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex OwnerPattern();

    [GeneratedRegex(@"\A[A-Za-z0-9._-]{1,100}\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex NamePattern();
}
