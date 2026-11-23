namespace AriadnevFeed.Infrastructure.Ingestion;

internal sealed class BlockedFeedAddressException : Exception
{
    public BlockedFeedAddressException()
    {
    }

    public BlockedFeedAddressException(string message)
        : base(message)
    {
    }

    public BlockedFeedAddressException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
