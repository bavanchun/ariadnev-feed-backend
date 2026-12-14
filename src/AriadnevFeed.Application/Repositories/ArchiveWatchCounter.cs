using System.Buffers;
using System.Text.Json;
using AriadnevFeed.Domain.Repositories;

namespace AriadnevFeed.Application.Repositories;

/// <summary>
/// Counts watch events (stars given) per repository name in GH Archive's newline-delimited events. Only the
/// names and their counts are held in memory.
/// </summary>
public sealed class ArchiveWatchCounter
{
    private const int InitialBufferSize = 64 * 1024;
    private const int MaxLineBytes = 4 * 1024 * 1024;

    private readonly Dictionary<string, int> _counts = new(StringComparer.OrdinalIgnoreCase);

    public async Task CountAsync(Stream events, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(events);

        var buffer = ArrayPool<byte>.Shared.Rent(InitialBufferSize);
        try
        {
            var held = 0;
            var skipping = false;
            while (true)
            {
                var read = await events.ReadAsync(buffer.AsMemory(held), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                held += read;
                var start = 0;
                while (buffer.AsSpan(start, held - start).IndexOf((byte)'\n') is var length and >= 0)
                {
                    if (!skipping)
                    {
                        CountLine(buffer.AsSpan(start, length));
                    }

                    skipping = false;
                    start += length + 1;
                }

                held -= start;
                buffer.AsSpan(start, held).CopyTo(buffer);
                if (held < buffer.Length)
                {
                    continue;
                }

                if (held >= MaxLineBytes)
                {
                    // No watch event is this long, so the rest of the line is dropped unread.
                    skipping = true;
                    held = 0;
                    continue;
                }

                var larger = ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
                buffer.AsSpan(0, held).CopyTo(larger);
                ArrayPool<byte>.Shared.Return(buffer);
                buffer = larger;
            }

            if (held > 0 && !skipping)
            {
                CountLine(buffer.AsSpan(0, held));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>The repositories with at least <paramref name="minimum"/> watch events, the most watched first.</summary>
    public IReadOnlyList<RepositoryFullName> AtLeast(int minimum) =>
    [
        .. _counts
            .Where(entry => entry.Value >= minimum)
            .OrderByDescending(entry => entry.Value)
            .ThenBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(entry => entry.Key.Split('/') is [var owner, var name] &&
                             RepositoryFullName.TryCreate(owner, name, out var fullName)
                ? fullName
                : null)
            .OfType<RepositoryFullName>(),
    ];

    private void CountLine(ReadOnlySpan<byte> line)
    {
        // Most events are of other types; this spares parsing them.
        if (line.IndexOf("\"WatchEvent\""u8) < 0)
        {
            return;
        }

        try
        {
            if (WatchedRepository(line) is { } name)
            {
                _counts[name] = _counts.GetValueOrDefault(name) + 1;
            }
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // A damaged line says nothing about any repository.
        }
    }

    private static string? WatchedRepository(ReadOnlySpan<byte> line)
    {
        var reader = new Utf8JsonReader(line);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            return null;
        }

        var isWatch = false;
        string? name = null;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("type"u8))
            {
                reader.Read();
                isWatch = reader.TokenType == JsonTokenType.String && reader.ValueTextEquals("WatchEvent"u8);
                if (!isWatch)
                {
                    return null;
                }
            }
            else if (reader.ValueTextEquals("repo"u8))
            {
                reader.Read();
                while (reader.TokenType != JsonTokenType.EndObject && reader.Read() &&
                       reader.TokenType == JsonTokenType.PropertyName)
                {
                    var isName = reader.ValueTextEquals("name"u8);
                    reader.Read();
                    if (isName)
                    {
                        name = reader.GetString();
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
            }
            else
            {
                reader.Skip();
            }
        }

        return isWatch ? name : null;
    }
}
