using AriadnevFeed.Domain;
using AriadnevFeed.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AriadnevFeed.Infrastructure.Ingestion;

public sealed class IngestionDbContext(DbContextOptions<IngestionDbContext> options)
    : DbContext(options), IModuleDbContext
{
    public static string Schema => "ingestion";

    internal DbSet<FeedSourceRecord> Sources => Set<FeedSourceRecord>();
    internal DbSet<SeenEntryRecord> SeenEntries => Set<SeenEntryRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.HasDefaultSchema(Schema);

        modelBuilder.Entity<FeedSourceRecord>(table =>
        {
            table.ToTable("sources");
            table.HasKey(row => row.Id);
            table.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
            table.Property(row => row.Key).HasColumnName("key").HasMaxLength(100).IsRequired();
            table.Property(row => row.Name).HasColumnName("name").HasMaxLength(200).IsRequired();
            table.Property(row => row.FeedUrl).HasColumnName("feed_url").HasMaxLength(FeedEntryLimits.MaxOriginalUrlLength).IsRequired();
            table.Property(row => row.SiteUrl).HasColumnName("site_url").HasMaxLength(FeedEntryLimits.MaxOriginalUrlLength).IsRequired();
            table.Property(row => row.Language).HasColumnName("language").HasMaxLength(8).IsRequired();
            table.Property(row => row.PollIntervalSeconds).HasColumnName("poll_interval_seconds").IsRequired();
            table.Property(row => row.Enabled).HasColumnName("enabled").IsRequired();
            table.Property(row => row.ExcerptPermitted).HasColumnName("excerpt_permitted").IsRequired();
            table.Property(row => row.ExcerptMaxLength).HasColumnName("excerpt_max_length").IsRequired();
            table.Property(row => row.ETag).HasColumnName("etag").HasMaxLength(512);
            table.Property(row => row.LastModified).HasColumnName("last_modified");
            table.Property(row => row.NextFetchAt).HasColumnName("next_fetch_at").IsRequired();
            table.Property(row => row.ConsecutiveFailures).HasColumnName("consecutive_failures").HasDefaultValue(0).IsRequired();

            table.HasIndex(row => row.Key).IsUnique();
            table.HasIndex(row => row.NextFetchAt).HasFilter("enabled");
        });

        modelBuilder.Entity<SeenEntryRecord>(table =>
        {
            table.ToTable("seen_entries");
            table.HasKey(row => new { row.SourceId, row.ExternalId });
            table.Property(row => row.SourceId).HasColumnName("source_id").ValueGeneratedNever();
            table.Property(row => row.ExternalId).HasColumnName("external_id").HasMaxLength(FeedEntryLimits.MaxExternalIdLength).IsRequired();
            table.Property(row => row.ContentHash).HasColumnName("content_hash").HasMaxLength(FeedEntryLimits.MaxContentHashLength).IsRequired();
            table.Property(row => row.FirstSeenAt).HasColumnName("first_seen_at").IsRequired();
            table.Property(row => row.LastSeenAt).HasColumnName("last_seen_at").IsRequired();

            table.HasOne<FeedSourceRecord>()
                .WithMany()
                .HasForeignKey(row => row.SourceId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }
}
