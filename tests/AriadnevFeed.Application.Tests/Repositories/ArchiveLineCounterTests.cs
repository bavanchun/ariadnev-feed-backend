using System.Globalization;
using System.Text;
using AriadnevFeed.Application.Repositories;
using Xunit;

namespace AriadnevFeed.Application.Tests.Repositories;

public sealed class ArchiveLineCounterTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(7)]
    public async Task OnlyWatchEventsAreCountedPerRepositoryHoweverTheStreamArrives(int chunk)
    {
        var lines = new StringBuilder();
        for (var index = 0; index < 100; index++)
        {
            lines.Append(Event("WatchEvent", "octo/popular", index));
            lines.Append(Event("PushEvent", "octo/pushed", index, """{"message":"\"WatchEvent\""}"""));
            lines.Append(Event(index < 5 ? "WatchEvent" : "ForkEvent", "Octo/Five", index));
            lines.Append(Event(index < 4 ? "WatchEvent" : "IssuesEvent", "octo/four", index));
        }

        lines.Append('\n');
        lines.Append("{\"type\":\"WatchEvent\",\"repo\":\n");
        lines.Append("not json \"WatchEvent\"\n");
        lines.Append(Event("WatchEvent", "not-a-full-name", 1));
        // The last line has no newline of its own.
        lines.Append(Event("WatchEvent", "OCTO/FIVE", 1).TrimEnd('\n'));
        var counter = new ArchiveWatchCounter();

        await using var stream = new ChunkedStream(Encoding.UTF8.GetBytes(lines.ToString()), chunk);
        await counter.CountAsync(stream, Token);

        Assert.Equal(["octo/popular", "Octo/Five"], counter.AtLeast(5).Select(name => name.ToString()), StringComparer.Ordinal);
        Assert.Equal(3, counter.AtLeast(4).Count);
        Assert.Equal(["octo/popular"], counter.AtLeast(7).Select(name => name.ToString()), StringComparer.Ordinal);
    }

    [Fact]
    public async Task LongLinesAreCountedAndAnAbsurdOneIsSkipped()
    {
        var text = Event("WatchEvent", "octo/long", 1, "\"" + new string('x', 200_000) + "\"") +
                   Event("WatchEvent", "octo/absurd", 2, "\"" + new string('x', 9_000_000) + "\"") +
                   Event("WatchEvent", "octo/after", 3);
        var counter = new ArchiveWatchCounter();

        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text));
        await counter.CountAsync(stream, Token);

        Assert.Equal(["octo/after", "octo/long"], counter.AtLeast(1).Select(name => name.ToString()), StringComparer.Ordinal);
    }

    private static string Event(string type, string repository, int id, string payload = "{}") =>
        string.Create(
            CultureInfo.InvariantCulture,
            $$$"""{"id":"{{{id}}}","type":"{{{type}}}","actor":{"id":1,"login":"someone"},"repo":{"id":{{{id}}},"name":"{{{repository}}}","url":"https://api.github.com/repos/{{{repository}}}"},"payload":{{{payload}}}}""") +
        "\n";

    /// <summary>Hands out a few bytes at a time, as a network stream may.</summary>
    private sealed class ChunkedStream(byte[] content, int chunk) : MemoryStream(content, writable: false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, chunk)], cancellationToken);
    }
}
