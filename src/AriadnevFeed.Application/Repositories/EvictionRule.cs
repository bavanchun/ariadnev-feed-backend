namespace AriadnevFeed.Application.Repositories;

/// <summary>
/// Which repositories stop being collected for lack of growth, and when one of them is collected again. A
/// repository that was ever ranked stays.
/// </summary>
public sealed class EvictionRule
{
    public int GainWindowDays { get; set; } = 30;

    public int PauseAfterDays { get; set; } = 60;

    public int PauseBelowGain { get; set; } = 10;

    public int DisplaceAfterDays { get; set; } = 30;

    public bool ShouldPause(RepositoryStanding standing, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(standing);
        return !standing.Ranked &&
               standing.FirstTrackedOn <= today.AddDays(-PauseAfterDays) &&
               standing.Gain < PauseBelowGain;
    }

    /// <summary>Whether a paused repository has grown enough since it was last read to be collected again.</summary>
    public bool ShouldResume(int starsWhenLastRead, int starsNow) => starsNow - starsWhenLastRead >= PauseBelowGain;

    /// <summary>The repositories that give up their place at the cap, the slowest growing first.</summary>
    public IReadOnlyList<Guid> SelectToDisplace(IEnumerable<RepositoryStanding> standings, int count, DateOnly today)
    {
        var trackedBy = today.AddDays(-DisplaceAfterDays);
        return
        [
            .. standings
                .Where(standing => !standing.Ranked && standing.Gain is not null && standing.FirstTrackedOn <= trackedBy)
                .OrderBy(standing => standing.Gain)
                .ThenBy(standing => standing.Id)
                .Take(count)
                .Select(standing => standing.Id),
        ];
    }
}
