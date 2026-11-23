using System.Globalization;

namespace AriadnevFeed.Api.Hypermedia;

public readonly record struct CachePolicy
{
    private CachePolicy(bool isPublic, TimeSpan maxAge)
    {
        IsPublic = isPublic;
        MaxAge = maxAge;
    }

    public bool IsPublic { get; }

    public TimeSpan MaxAge { get; }

    public string HeaderValue => IsPublic
        ? string.Create(CultureInfo.InvariantCulture, $"public, max-age={(long)MaxAge.TotalSeconds}")
        : "private, no-store";

    public static CachePolicy PrivateNoStore { get; } = new(isPublic: false, maxAge: TimeSpan.Zero);

    public static CachePolicy Public(TimeSpan maxAge)
    {
        if (maxAge < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maxAge), maxAge, "Cache max-age must be non-negative.");
        }

        return new CachePolicy(isPublic: true, maxAge: maxAge);
    }
}
