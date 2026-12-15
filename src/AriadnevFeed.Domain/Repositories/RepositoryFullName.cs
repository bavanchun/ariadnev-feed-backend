using System.Diagnostics.CodeAnalysis;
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
        fullName = IsValidOwner(owner) && IsValidName(name)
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

    /// <summary>Whether <paramref name="owner"/> is a valid GitHub account name.</summary>
    public static bool IsValidOwner([NotNullWhen(true)] string? owner) => owner is not null && OwnerPattern().IsMatch(owner);

    /// <summary>
    /// Whether <paramref name="name"/> is a valid GitHub repository name. "." and ".." fit the character set but
    /// are path segments, not repository names.
    /// </summary>
    public static bool IsValidName([NotNullWhen(true)] string? name) => name is not null && name is not ("." or "..") && NamePattern().IsMatch(name);

    [GeneratedRegex(@"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex OwnerPattern();

    [GeneratedRegex(@"\A[A-Za-z0-9._-]{1,100}\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex NamePattern();
}
