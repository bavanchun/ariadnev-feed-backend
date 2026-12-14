namespace AriadnevFeed.Application.Repositories;

public interface IArchiveReader
{
    /// <summary>
    /// Streams the decompressed events of one UTC hour to <paramref name="read"/>. Throws
    /// <see cref="ArchiveReadException"/> when the file cannot be read to its end.
    /// </summary>
    Task ReadHourAsync(
        DateOnly day,
        int hour,
        Func<Stream, CancellationToken, Task> read,
        CancellationToken cancellationToken);
}
