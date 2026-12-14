namespace AriadnevFeed.Infrastructure.Outbound;

public sealed class BlockedFeedAddressException : Exception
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
