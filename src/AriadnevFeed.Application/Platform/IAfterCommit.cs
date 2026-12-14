namespace AriadnevFeed.Application.Platform;

/// <summary>
/// Defers a side effect until the active unit of work has committed. Use it for effects that must
/// describe committed state only, such as telemetry; anything that must happen belongs in the outbox.
/// </summary>
public interface IAfterCommit
{
    /// <summary>
    /// Runs <paramref name="effect"/> once after the active transaction commits, and never when it
    /// rolls back. A failing effect is logged and does not fail the committed work.
    /// </summary>
    /// <exception cref="InvalidOperationException">No unit of work transaction is active.</exception>
    void Run(Action effect);
}
