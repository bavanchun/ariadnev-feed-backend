using System.Buffers.Binary;
using System.Buffers.Text;
using AriadnevFeed.Api.Hypermedia;
using Xunit;

namespace AriadnevFeed.Api.ContractTests;

public sealed class CursorCodecTests
{
    [Fact]
    public void RoundTripsTimestampAndIdInUtc()
    {
        var timestamp = new DateTimeOffset(2026, 11, 23, 14, 30, 15, 123, TimeSpan.FromHours(7)).AddTicks(4567);
        var id = Guid.CreateVersion7(timestamp);

        var encoded = CursorCodec.Encode(timestamp, id);

        Assert.NotEmpty(encoded);
        Assert.DoesNotContain("+", encoded, StringComparison.Ordinal);
        Assert.DoesNotContain("/", encoded, StringComparison.Ordinal);
        Assert.DoesNotContain("=", encoded, StringComparison.Ordinal);

        Assert.True(CursorCodec.TryDecode(encoded, out var decoded));
        Assert.Equal(TimeSpan.Zero, decoded.Timestamp.Offset);
        Assert.Equal(timestamp.UtcTicks, decoded.Timestamp.UtcTicks);
        Assert.Equal(id, decoded.Id);
    }

    [Fact]
    public void EncodeRejectsEmptyGuid()
    {
        Assert.Throws<ArgumentException>(() => CursorCodec.Encode(DateTimeOffset.UtcNow, Guid.Empty));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("short")]
    [InlineData("not+valid/base64url==")]
    [InlineData("invalid!characters@in#cursor$value")]
    public void RejectsMalformedOrNonBase64UrlInput(string? input)
    {
        Assert.False(CursorCodec.TryDecode(input, out var decoded));
        Assert.Equal(default, decoded);
    }

    [Fact]
    public void RejectsTruncatedAndExtendedCursors()
    {
        var encoded = CursorCodec.Encode(DateTimeOffset.UtcNow, Guid.CreateVersion7());

        Assert.False(CursorCodec.TryDecode(encoded[..^1], out _));
        Assert.False(CursorCodec.TryDecode(encoded + "A", out _));
    }

    [Theory]
    [InlineData((byte)0)]
    [InlineData((byte)2)]
    [InlineData((byte)255)]
    public void RejectsUnknownVersionByte(byte version)
    {
        Span<byte> payload = stackalloc byte[25];
        payload[0] = version;
        BinaryPrimitives.WriteInt64BigEndian(payload.Slice(1, 8), DateTimeOffset.UtcNow.UtcTicks);
        Guid.CreateVersion7().TryWriteBytes(payload.Slice(9, 16), bigEndian: true, out _);

        var encoded = Base64Url.EncodeToString(payload);

        Assert.False(CursorCodec.TryDecode(encoded, out _));
    }

    [Theory]
    [InlineData(-1L)]
    [InlineData(long.MaxValue)]
    public void RejectsOutOfRangeUtcTicks(long invalidTicks)
    {
        Span<byte> payload = stackalloc byte[25];
        payload[0] = 1;
        BinaryPrimitives.WriteInt64BigEndian(payload.Slice(1, 8), invalidTicks);
        Guid.CreateVersion7().TryWriteBytes(payload.Slice(9, 16), bigEndian: true, out _);

        var encoded = Base64Url.EncodeToString(payload);

        Assert.False(CursorCodec.TryDecode(encoded, out _));
    }

    [Fact]
    public void RejectsEmptyGuidPayload()
    {
        Span<byte> payload = stackalloc byte[25];
        payload[0] = 1;
        BinaryPrimitives.WriteInt64BigEndian(payload.Slice(1, 8), DateTimeOffset.UtcNow.UtcTicks);

        var encoded = Base64Url.EncodeToString(payload);

        Assert.False(CursorCodec.TryDecode(encoded, out _));
    }
}
