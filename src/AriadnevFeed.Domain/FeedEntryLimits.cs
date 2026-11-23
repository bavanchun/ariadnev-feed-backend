namespace AriadnevFeed.Domain;

public static class FeedEntryLimits
{
    public const int MaxOriginalUrlLength = 2048;
    public const int MaxExternalIdLength = 1024;
    public const int MaxTitleLength = 500;
    public const int MaxExcerptLength = 500;
    public const int MaxContentHashLength = 64;
    public const string HashedExternalIdPrefix = "sha256:";
}
