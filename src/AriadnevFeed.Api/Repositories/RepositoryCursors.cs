using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using AriadnevFeed.Application.Repositories.Queries;

namespace AriadnevFeed.Api.Repositories;

/// <summary>
/// The opaque cursors of the ranking and star-history pages. A ranking cursor names the run and the last rank
/// read, so every page of a walk comes from the same run; a star-history cursor names the day the next window
/// ends on. Each starts with its own marker byte, so one kind is never read as the other.
/// </summary>
public static class RepositoryCursors
{
    public const int MaxLength = 64;

    private const byte RankingMarker = 0x52;
    private const byte StarHistoryMarker = 0x48;
    private const int RankingLength = 1 + 16 + sizeof(int);
    private const int StarHistoryLength = 1 + sizeof(int);

    public static string EncodeRanking(RankingPosition position)
    {
        ArgumentNullException.ThrowIfNull(position);
        if (position.RunId == Guid.Empty)
        {
            throw new ArgumentException("Ranking cursor run identifier cannot be empty.", nameof(position));
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(position.Rank, nameof(position));
        Span<byte> payload = stackalloc byte[RankingLength];
        payload[0] = RankingMarker;
        position.RunId.TryWriteBytes(payload.Slice(1, 16), bigEndian: true, out _);
        BinaryPrimitives.WriteInt32BigEndian(payload[17..], position.Rank);
        return Base64Url.EncodeToString(payload);
    }

    public static bool TryDecodeRanking(string? cursor, out RankingPosition? position)
    {
        position = null;
        Span<byte> payload = stackalloc byte[RankingLength];
        if (!TryDecode(cursor, payload, RankingMarker))
        {
            return false;
        }

        var runId = new Guid(payload.Slice(1, 16), bigEndian: true);
        var rank = BinaryPrimitives.ReadInt32BigEndian(payload[17..]);
        if (runId == Guid.Empty || rank <= 0)
        {
            return false;
        }

        position = new RankingPosition(runId, rank);
        return true;
    }

    public static string EncodeStarHistory(DateOnly windowEnd)
    {
        Span<byte> payload = stackalloc byte[StarHistoryLength];
        payload[0] = StarHistoryMarker;
        BinaryPrimitives.WriteInt32BigEndian(payload[1..], windowEnd.DayNumber);
        return Base64Url.EncodeToString(payload);
    }

    public static bool TryDecodeStarHistory(string? cursor, out DateOnly windowEnd)
    {
        windowEnd = default;
        Span<byte> payload = stackalloc byte[StarHistoryLength];
        if (!TryDecode(cursor, payload, StarHistoryMarker))
        {
            return false;
        }

        var dayNumber = BinaryPrimitives.ReadInt32BigEndian(payload[1..]);
        if (dayNumber < DateOnly.MinValue.DayNumber || dayNumber > DateOnly.MaxValue.DayNumber)
        {
            return false;
        }

        windowEnd = DateOnly.FromDayNumber(dayNumber);
        return true;
    }

    private static bool TryDecode(string? cursor, Span<byte> payload, byte marker)
    {
        var encodedLength = Base64Url.GetEncodedLength(payload.Length);
        if (string.IsNullOrEmpty(cursor) || cursor.Length != encodedLength)
        {
            return false;
        }

        var status = Base64Url.DecodeFromChars(cursor, payload, out var charsConsumed, out var bytesWritten);
        if (status != OperationStatus.Done || charsConsumed != encodedLength || bytesWritten != payload.Length ||
            payload[0] != marker)
        {
            return false;
        }

        // Only the one spelling this codec writes is accepted, so a cursor cannot be varied into another key.
        Span<char> canonical = stackalloc char[encodedLength];
        return Base64Url.TryEncodeToChars(payload, canonical, out var written) &&
            written == encodedLength &&
            cursor.AsSpan().SequenceEqual(canonical);
    }
}
