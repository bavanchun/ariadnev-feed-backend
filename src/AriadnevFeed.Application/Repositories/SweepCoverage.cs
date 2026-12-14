namespace AriadnevFeed.Application.Repositories;

/// <summary>Active repositories, and how many of them have a star count for the day.</summary>
public sealed record SweepCoverage(int Active, int Snapshotted)
{
    public double Ratio => Active == 0 ? 1 : (double)Snapshotted / Active;
}
