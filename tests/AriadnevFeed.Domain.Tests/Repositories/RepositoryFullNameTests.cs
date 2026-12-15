using AriadnevFeed.Domain.Repositories;
using Xunit;

namespace AriadnevFeed.Domain.Tests.Repositories;

public sealed class RepositoryFullNameTests
{
    public static TheoryData<string, string> ValidNames => new()
    {
        { "dotnet", "runtime" },
        { "a", "b" },
        { "0-Org", "My.Repo_name-2" },
        { new string('a', 39), new string('b', 100) },
        { "owner", ".github" },
        { "owner", "..." },
    };

    public static TheoryData<string, string> InvalidNames => new()
    {
        { "", "repo" },
        { "-owner", "repo" },
        { "own_er", "repo" },
        { "own.er", "repo" },
        { "own/er", "repo" },
        { "owner\n", "repo" },
        { "ownér", "repo" },
        { new string('a', 40), "repo" },
        { "owner", "" },
        { "owner", "." },
        { "owner", ".." },
        { "owner", "re/po" },
        { "owner", "re po" },
        { "owner", "repo\n" },
        { "owner", "repo?tab" },
        { "owner", new string('b', 101) },
    };

    [Theory]
    [MemberData(nameof(ValidNames))]
    public void AcceptsGitHubNamesAndKeepsTheirSpelling(string owner, string name)
    {
        var fullName = RepositoryFullName.Create(owner, name);

        Assert.Equal(owner, fullName.Owner);
        Assert.Equal(name, fullName.Name);
        Assert.Equal($"{owner}/{name}", fullName.ToString());
        Assert.True(RepositoryFullName.TryCreate(owner, name, out var tried));
        Assert.Equal(fullName, tried);
    }

    [Theory]
    [MemberData(nameof(InvalidNames))]
    public void RejectsNamesGitHubDoesNotAllow(string owner, string name)
    {
        Assert.ThrowsAny<ArgumentException>(() => RepositoryFullName.Create(owner, name));
        Assert.False(RepositoryFullName.TryCreate(owner, name, out var fullName));
        Assert.Null(fullName);
    }

    [Fact]
    public void KeyIsTheLowerCaseOwnerAndNameSoLookupIgnoresCase()
    {
        var published = RepositoryFullName.Create("DotNet", "AspNetCore");
        var requested = RepositoryFullName.Create("dotnet", "aspnetcore");

        Assert.Equal("dotnet/aspnetcore", published.Key);
        Assert.Equal(published.Key, requested.Key);
    }

    [Fact]
    public void MissingPartsAreRejected()
    {
        Assert.False(RepositoryFullName.TryCreate(null, "repo", out _));
        Assert.False(RepositoryFullName.TryCreate("owner", null, out _));
        Assert.False(RepositoryFullName.IsValidOwner(null));
        Assert.False(RepositoryFullName.IsValidName(null));
    }

    [Theory]
    [MemberData(nameof(InvalidNames))]
    public void EachPartIsCheckedOnItsOwnSoTheFaultyOneCanBeNamed(string owner, string name)
    {
        var ownerValid = RepositoryFullName.IsValidOwner(owner);
        var nameValid = RepositoryFullName.IsValidName(name);

        Assert.False(ownerValid && nameValid);
        Assert.Equal(RepositoryFullName.TryCreate(owner, "repo", out _), ownerValid);
        Assert.Equal(RepositoryFullName.TryCreate("owner", name, out _), nameValid);
    }
}
