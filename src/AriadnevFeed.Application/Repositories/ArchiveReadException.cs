namespace AriadnevFeed.Application.Repositories;

public sealed class ArchiveReadException : Exception
{
    public ArchiveReadException()
    {
    }

    public ArchiveReadException(string message)
        : base(message)
    {
    }

    public ArchiveReadException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
