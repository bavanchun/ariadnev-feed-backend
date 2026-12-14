namespace AriadnevFeed.Tests.Support;

/// <summary>A clock that shows the time a test sets. Timers still run in real time.</summary>
public sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider
{
    private long _ticks = now.UtcTicks;

    public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

    public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
}
