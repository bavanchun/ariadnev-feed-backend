namespace AriadnevFeed.Application.Repositories;

/// <summary>Stores one batch of the sweep for <see cref="Day"/>.</summary>
public sealed record RecordSnapshotBatch(
    DateOnly Day,
    DateTimeOffset CapturedAt,
    IReadOnlyList<SweepReading> Readings) : ICommand;
