using AriadnevFeed.Domain;
using AriadnevFeed.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AriadnevFeed.Infrastructure.Feed;

public sealed class FeedDbContext(DbContextOptions<FeedDbContext> options)
    : DbContext(options), IModuleDbContext
{
    public static string Schema => "feed";

    internal DbSet<FeedSourceSummaryRecord> Sources => Set<FeedSourceSummaryRecord>();
    internal DbSet<FeedItemRecord> Items => Set<FeedItemRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.HasDefaultSchema(Schema);

        modelBuilder.Entity<FeedSourceSummaryRecord>(table =>
        {
            table.ToTable("sources");
            table.HasKey(row => row.Id);
            table.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
            table.Property(row => row.Key).HasColumnName("key").HasMaxLength(100).IsRequired();
            table.Property(row => row.Name).HasColumnName("name").HasMaxLength(200).IsRequired();
            table.Property(row => row.SiteUrl).HasColumnName("site_url").HasMaxLength(FeedEntryLimits.MaxOriginalUrlLength).IsRequired();
            table.Property(row => row.UpdatedAt).HasColumnName("updated_at").IsRequired();
        });

        modelBuilder.Entity<FeedItemRecord>(table =>
        {
            table.ToTable("items");
            table.HasKey(row => row.Id);
            table.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
            table.Property(row => row.SourceId).HasColumnName("source_id").IsRequired();
            table.Property(row => row.ExternalId).HasColumnName("external_id").HasMaxLength(FeedEntryLimits.MaxExternalIdLength).IsRequired();
            table.Property(row => row.Title).HasColumnName("title").HasMaxLength(FeedEntryLimits.MaxTitleLength).IsRequired();
            table.Property(row => row.OriginalUrl).HasColumnName("original_url").HasMaxLength(FeedEntryLimits.MaxOriginalUrlLength).IsRequired();
            table.Property(row => row.Excerpt).HasColumnName("excerpt").HasMaxLength(FeedEntryLimits.MaxExcerptLength);
            table.Property(row => row.Language).HasColumnName("language").HasMaxLength(8).IsRequired();
            table.Property(row => row.PublishedAt).HasColumnName("published_at");
            table.Property(row => row.ListedAt).HasColumnName("listed_at").IsRequired();
            table.Property(row => row.ContentHash).HasColumnName("content_hash").HasMaxLength(FeedEntryLimits.MaxContentHashLength).IsRequired();
            table.Property(row => row.ObservedAt).HasColumnName("observed_at").IsRequired();
            table.Property(row => row.CreatedAt).HasColumnName("created_at").IsRequired();
            table.Property(row => row.UpdatedAt).HasColumnName("updated_at").IsRequired();

            table.HasIndex(row => new { row.SourceId, row.ExternalId }).IsUnique();
            table.HasIndex(row => new { row.ListedAt, row.Id }).IsDescending();

            table.HasOne(row => row.Source)
                .WithMany()
                .HasForeignKey(row => row.SourceId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }
}
