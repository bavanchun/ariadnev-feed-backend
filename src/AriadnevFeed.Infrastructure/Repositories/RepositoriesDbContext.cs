using AriadnevFeed.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AriadnevFeed.Infrastructure.Repositories;

public sealed class RepositoriesDbContext(DbContextOptions<RepositoriesDbContext> options)
    : DbContext(options), IModuleDbContext
{
    public static string Schema => "repositories";

    internal DbSet<RepositoryRecord> Repositories => Set<RepositoryRecord>();
    internal DbSet<RepositoryAliasRecord> Aliases => Set<RepositoryAliasRecord>();
    internal DbSet<StarSnapshotRecord> StarSnapshots => Set<StarSnapshotRecord>();
    internal DbSet<JobRunRecord> JobRuns => Set<JobRunRecord>();
    internal DbSet<RankingRunRecord> RankingRuns => Set<RankingRunRecord>();
    internal DbSet<RankingEntryRecord> RankingEntries => Set<RankingEntryRecord>();
    internal DbSet<RankingPublicationRecord> RankingPublications => Set<RankingPublicationRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.HasDefaultSchema(Schema);

        MapRepositories(modelBuilder);
        MapStarSnapshots(modelBuilder);
        MapJobRuns(modelBuilder);
        MapRankings(modelBuilder);
    }

    private static void MapRepositories(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<RepositoryRecord>(table =>
        {
            table.ToTable("repositories");
            table.HasKey(row => row.Id);
            table.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
            table.Property(row => row.GitHubNodeId).HasColumnName("github_node_id").IsRequired();
            table.Property(row => row.Owner).HasColumnName("owner").IsRequired();
            table.Property(row => row.Name).HasColumnName("name").IsRequired();
            table.Property(row => row.FullNameKey).HasColumnName("full_name_key").IsRequired();
            table.Property(row => row.Description).HasColumnName("description");
            table.Property(row => row.PrimaryLanguage).HasColumnName("primary_language");
            table.Property(row => row.Topics).HasColumnName("topics").IsRequired();
            table.Property(row => row.LicenceSpdx).HasColumnName("licence_spdx");
            table.Property(row => row.Homepage).HasColumnName("homepage");
            table.Property(row => row.IsFork).HasColumnName("is_fork").IsRequired();
            table.Property(row => row.IsArchived).HasColumnName("is_archived").IsRequired();
            table.Property(row => row.Stars).HasColumnName("stars").IsRequired();
            table.Property(row => row.Forks).HasColumnName("forks").IsRequired();
            table.Property(row => row.GitHubCreatedAt).HasColumnName("github_created_at").IsRequired();
            table.Property(row => row.FirstTrackedOn).HasColumnName("first_tracked_on").IsRequired();
            table.Property(row => row.LastSnapshotOn).HasColumnName("last_snapshot_on");
            table.Property(row => row.State).HasColumnName("state").IsRequired();
            table.Property(row => row.StateChangedAt).HasColumnName("state_changed_at").IsRequired();
            table.Property(row => row.DiscoveredVia).HasColumnName("discovered_via").IsRequired();

            table.HasIndex(row => row.GitHubNodeId).IsUnique();
            table.HasIndex(row => row.FullNameKey).IsUnique();
            table.HasIndex(row => new { row.State, row.LastSnapshotOn });
        });

        modelBuilder.Entity<RepositoryAliasRecord>(table =>
        {
            table.ToTable("repository_aliases");
            table.HasKey(row => row.Id);
            table.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
            table.Property(row => row.FullNameKey).HasColumnName("full_name_key").IsRequired();
            table.Property(row => row.RepositoryId).HasColumnName("repository_id").IsRequired();
            table.Property(row => row.RetiredAt).HasColumnName("retired_at").IsRequired();

            table.HasIndex(row => row.FullNameKey).IsUnique();
            table.HasOne<RepositoryRecord>().WithMany().HasForeignKey(row => row.RepositoryId).OnDelete(DeleteBehavior.Restrict);
        });
    }

    private static void MapStarSnapshots(ModelBuilder modelBuilder)
    {
        // The database table is partitioned by month on snapshot_date, which EF cannot express: the initial
        // migration creates it with SQL. A later migration that EF generates against this entity must be
        // checked by hand, because a table rebuild or a new unique index without snapshot_date fails or
        // loses the partitioning.
        modelBuilder.Entity<StarSnapshotRecord>(table =>
        {
            table.ToTable("star_snapshots");
            table.HasKey(row => new { row.Id, row.SnapshotDate });
            table.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
            table.Property(row => row.RepositoryId).HasColumnName("repository_id").IsRequired();
            table.Property(row => row.SnapshotDate).HasColumnName("snapshot_date").IsRequired();
            table.Property(row => row.CapturedAt).HasColumnName("captured_at").IsRequired();
            table.Property(row => row.Stars).HasColumnName("stars").IsRequired();
            table.Property(row => row.Forks).HasColumnName("forks").IsRequired();

            table.HasIndex(row => new { row.RepositoryId, row.SnapshotDate }).IsUnique();

            // The ranking reads every repository's count of one day: this answers it from the index alone.
            table.HasIndex(row => new { row.SnapshotDate, row.RepositoryId }).IncludeProperties(row => row.Stars);
            table.HasOne<RepositoryRecord>().WithMany().HasForeignKey(row => row.RepositoryId).OnDelete(DeleteBehavior.Restrict);
        });
    }

    private static void MapJobRuns(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<JobRunRecord>(table =>
        {
            table.ToTable("job_runs");
            table.HasKey(row => row.Id);
            table.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
            table.Property(row => row.Job).HasColumnName("job").IsRequired();
            table.Property(row => row.RunKey).HasColumnName("run_key").IsRequired();
            table.Property(row => row.StartedAt).HasColumnName("started_at").IsRequired();
            table.Property(row => row.HeartbeatAt).HasColumnName("heartbeat_at").IsRequired();
            table.Property(row => row.FinishedAt).HasColumnName("finished_at");
            table.Property(row => row.Outcome).HasColumnName("outcome");
            table.Property(row => row.Detail).HasColumnName("detail");

            table.HasIndex(row => new { row.Job, row.RunKey }).IsUnique();
        });
    }

    private static void MapRankings(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<RankingRunRecord>(table =>
        {
            table.ToTable("ranking_runs");
            table.HasKey(row => row.Id);
            table.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
            table.Property(row => row.Period).HasColumnName("period").IsRequired();
            table.Property(row => row.AsOf).HasColumnName("as_of").IsRequired();
            table.Property(row => row.BaselineDate).HasColumnName("baseline_date").IsRequired();
            table.Property(row => row.EligibleCount).HasColumnName("eligible_count").IsRequired();
            table.Property(row => row.ComputedAt).HasColumnName("computed_at").IsRequired();

            table.HasIndex(row => new { row.Period, row.AsOf }).IsUnique();
        });

        modelBuilder.Entity<RankingEntryRecord>(table =>
        {
            table.ToTable("ranking_entries");
            table.HasKey(row => row.Id);
            table.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
            table.Property(row => row.RunId).HasColumnName("run_id").IsRequired();
            table.Property(row => row.Rank).HasColumnName("rank").IsRequired();
            table.Property(row => row.RepositoryId).HasColumnName("repository_id").IsRequired();
            table.Property(row => row.StarsStart).HasColumnName("stars_start").IsRequired();
            table.Property(row => row.StarsEnd).HasColumnName("stars_end").IsRequired();
            table.Property(row => row.Gain).HasColumnName("gain").IsRequired();
            table.Property(row => row.GrowthRatio).HasColumnName("growth_ratio");
            table.Property(row => row.PreviousRank).HasColumnName("previous_rank");

            table.HasIndex(row => new { row.RunId, row.Rank }).IsUnique();
            table.HasIndex(row => new { row.RepositoryId, row.RunId });
            table.HasOne<RankingRunRecord>().WithMany().HasForeignKey(row => row.RunId).OnDelete(DeleteBehavior.Restrict);
            table.HasOne<RepositoryRecord>().WithMany().HasForeignKey(row => row.RepositoryId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<RankingPublicationRecord>(table =>
        {
            table.ToTable("ranking_publications");
            table.HasKey(row => row.Id);
            table.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
            table.Property(row => row.AsOf).HasColumnName("as_of").IsRequired();
            table.Property(row => row.Periods).HasColumnName("periods").IsRequired();
            table.Property(row => row.PublishedAt).HasColumnName("published_at").IsRequired();

            table.HasIndex(row => row.AsOf).IsUnique();
        });
    }
}
