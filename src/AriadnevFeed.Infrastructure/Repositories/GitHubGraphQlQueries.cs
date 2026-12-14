using System.Globalization;
using System.Text;
using AriadnevFeed.Domain.Repositories;

namespace AriadnevFeed.Infrastructure.Repositories;

/// <summary>The two repository queries. Values travel as variables, never inside the query text.</summary>
internal static class GitHubGraphQlQueries
{
    public const int NodeBatchSize = 100;
    public const int NameBatchSize = 50;

    // A repository has at most 20 topics.
    private const string Fields = """
        fragment Fields on Repository {
          id nameWithOwner description homepageUrl isFork isArchived isDisabled isMirror
          stargazerCount forkCount createdAt
          primaryLanguage { name }
          licenseInfo { spdxId }
          repositoryTopics(first: 20) { nodes { topic { name } } }
        }
        """;

    private const string RateLimit = "rateLimit { cost remaining resetAt }";

    public static (string Query, IReadOnlyDictionary<string, object> Variables) Nodes(IReadOnlyList<string> nodeIds) =>
    (
        $"query($ids: [ID!]!) {{ nodes(ids: $ids) {{ ...Fields }} {RateLimit} }}\n{Fields}",
        new Dictionary<string, object>(StringComparer.Ordinal) { ["ids"] = nodeIds });

    /// <summary>One alias <c>r0</c>, <c>r1</c>, ... per name. GitHub follows a rename to the new name.</summary>
    public static (string Query, IReadOnlyDictionary<string, object> Variables) Names(IReadOnlyList<RepositoryFullName> names)
    {
        var parameters = new StringBuilder();
        var selections = new StringBuilder();
        var variables = new Dictionary<string, object>(StringComparer.Ordinal);
        for (var index = 0; index < names.Count; index++)
        {
            var suffix = index.ToString(CultureInfo.InvariantCulture);
            parameters.Append(index == 0 ? string.Empty : ", ")
                .Append("$o").Append(suffix).Append(": String!, $n").Append(suffix).Append(": String!");
            selections.Append(" r").Append(suffix)
                .Append(": repository(owner: $o").Append(suffix).Append(", name: $n").Append(suffix)
                .Append(", followRenames: true) { ...Fields }");
            variables["o" + suffix] = names[index].Owner;
            variables["n" + suffix] = names[index].Name;
        }

        return ($"query({parameters}) {{{selections} {RateLimit} }}\n{Fields}", variables);
    }
}
