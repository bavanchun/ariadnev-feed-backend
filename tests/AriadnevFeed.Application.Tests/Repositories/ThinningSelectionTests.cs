using AriadnevFeed.Application.Repositories;
using Xunit;

namespace AriadnevFeed.Application.Tests.Repositories;

public sealed class ThinningSelectionTests
{
    [Theory]
    [InlineData("2027-02-01", "2026-01-01")]
    [InlineData("2027-02-28", "2026-01-01")]
    [InlineData("2027-03-01", "2026-02-01")]
    public void OnlyWholeMonthsOlderThanThirteenMonthsAreThinned(string today, string cutoff)
    {
        Assert.Equal(
            DateOnly.ParseExact(cutoff, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            SnapshotRetention.ThinningCutoff(
                DateOnly.ParseExact(today, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)));
    }

    [Fact]
    public void MondaysAreTheRowsThatStay() => Assert.Equal(DayOfWeek.Monday, SnapshotRetention.KeptWeekday);
}
