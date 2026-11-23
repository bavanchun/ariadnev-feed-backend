using AriadnevFeed.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AriadnevFeed.Infrastructure.Platform;

public sealed class PlatformDbContext(DbContextOptions<PlatformDbContext> options)
    : DbContext(options), IModuleDbContext
{
    public static string Schema => "platform";

    internal DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();
    internal DbSet<InboxMessage> InboxMessages => Set<InboxMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.HasDefaultSchema(Schema);
        modelBuilder.Entity<OutboxMessage>(table =>
        {
            table.ToTable("outbox_messages");
            table.HasKey(row => row.Id);
            table.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
            table.Property(row => row.EventName).HasColumnName("event_name");
            table.Property(row => row.Payload).HasColumnName("payload").HasColumnType("jsonb");
            table.Property(row => row.CreatedAt).HasColumnName("created_at");
            table.Property(row => row.PublishedAt).HasColumnName("published_at");
            table.Property(row => row.Attempts).HasColumnName("attempts").HasDefaultValue(0);
            table.Property(row => row.LastError).HasColumnName("last_error");
            table.Property(row => row.NextAttemptAt).HasColumnName("next_attempt_at");
            table.Property(row => row.ParkedAt).HasColumnName("parked_at");
            table.Property(row => row.TraceParent).HasColumnName("trace_parent");
            table.Property(row => row.TraceState).HasColumnName("trace_state");
            table.HasIndex(row => new { row.CreatedAt, row.Id }).HasFilter("published_at IS NULL AND parked_at IS NULL");
            table.HasIndex(row => row.ParkedAt).HasFilter("parked_at IS NOT NULL");
        });
        modelBuilder.Entity<InboxMessage>(table =>
        {
            table.ToTable("inbox_messages");
            table.HasKey(row => row.Id);
            table.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
            table.Property(row => row.ProcessedAt).HasColumnName("processed_at");
        });
    }
}
