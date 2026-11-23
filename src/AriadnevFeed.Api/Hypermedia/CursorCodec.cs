using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;

namespace AriadnevFeed.Api.Hypermedia;

public static class CursorCodec
{
    private const byte CurrentVersion = 1;
    private const int PayloadLength = 1 + sizeof(long) + 16;
    private static readonly int EncodedLength = Base64Url.GetEncodedLength(PayloadLength);

    public static string Encode(CursorPosition position) => Encode(position.Timestamp, position.Id);

    public static string Encode(DateTimeOffset timestamp, Guid id)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("Cursor identifier cannot be empty.", nameof(id));
        }

        Span<byte> payload = stackalloc byte[PayloadLength];
        payload[0] = CurrentVersion;
        BinaryPrimitives.WriteInt64BigEndian(payload.Slice(1, sizeof(long)), timestamp.UtcTicks);
        id.TryWriteBytes(payload.Slice(1 + sizeof(long), 16), bigEndian: true, out _);
        return Base64Url.EncodeToString(payload);
    }

    public static bool TryDecode(string? cursor, out CursorPosition position)
    {
        position = default;
        if (string.IsNullOrEmpty(cursor) || cursor.Length != EncodedLength)
        {
            return false;
        }

        Span<byte> payload = stackalloc byte[PayloadLength];
        var status = Base64Url.DecodeFromChars(cursor, payload, out var charsConsumed, out var bytesWritten);
        if (status != OperationStatus.Done || charsConsumed != EncodedLength || bytesWritten != PayloadLength)
        {
            return false;
        }

        if (payload[0] != CurrentVersion)
        {
            return false;
        }

        var utcTicks = BinaryPrimitives.ReadInt64BigEndian(payload.Slice(1, sizeof(long)));
        if (utcTicks < DateTimeOffset.MinValue.UtcTicks || utcTicks > DateTimeOffset.MaxValue.UtcTicks)
        {
            return false;
        }

        var id = new Guid(payload.Slice(1 + sizeof(long), 16), bigEndian: true);
        if (id == Guid.Empty)
        {
            return false;
        }

        Span<char> canonical = stackalloc char[EncodedLength];
        if (!Base64Url.TryEncodeToChars(payload, canonical, out var encodedChars) ||
            encodedChars != EncodedLength ||
            !cursor.AsSpan().SequenceEqual(canonical))
        {
            return false;
        }

        position = new CursorPosition(new DateTimeOffset(utcTicks, TimeSpan.Zero), id);
        return true;
    }
}
