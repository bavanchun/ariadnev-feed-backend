using AriadnevFeed.Domain.Platform;
using Xunit;

namespace AriadnevFeed.Domain.Tests;

public sealed class MessageIdTests
{
    [Fact]
    public void EncodesCreationTimeInVersionSevenIdentifiers()
    {
        var earlier = MessageId.Create(DateTimeOffset.UnixEpoch);
        var later = MessageId.Create(DateTimeOffset.UnixEpoch.AddMilliseconds(1));

        Assert.Equal(7, earlier.Version);
        Assert.Equal(7, later.Version);
        Assert.True(earlier.CompareTo(later) < 0);
    }
}
