using System.Globalization;

namespace AriadnevFeed.Domain.Identity;

public readonly record struct GitHubAccountId
{
    public GitHubAccountId(long value)
    {
        if (value <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, "GitHub account identifier must be positive.");
        }

        Value = value;
    }

    public long Value { get; }

    public string ProviderKey => Value.ToString(CultureInfo.InvariantCulture);

    public override string ToString() => ProviderKey;
}
