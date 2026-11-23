using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AriadnevFeed.Infrastructure.Ingestion.Migrations;

/// <inheritdoc />
public partial class CreateIngestionSchema : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.EnsureSchema(name: "ingestion");
        CreateSourcesTable(migrationBuilder);
        CreateSeenEntriesTable(migrationBuilder);

        migrationBuilder.CreateIndex(
            name: "IX_sources_key",
            schema: "ingestion",
            table: "sources",
            column: "key",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_sources_next_fetch_at",
            schema: "ingestion",
            table: "sources",
            column: "next_fetch_at",
            filter: "enabled");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.DropTable(name: "seen_entries", schema: "ingestion");
        migrationBuilder.DropTable(name: "sources", schema: "ingestion");
    }

    private static void CreateSourcesTable(MigrationBuilder migrationBuilder) =>
        migrationBuilder.CreateTable(
            name: "sources",
            schema: "ingestion",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                key = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                feed_url = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                site_url = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                language = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                poll_interval_seconds = table.Column<int>(type: "integer", nullable: false),
                enabled = table.Column<bool>(type: "boolean", nullable: false),
                excerpt_permitted = table.Column<bool>(type: "boolean", nullable: false),
                excerpt_max_length = table.Column<int>(type: "integer", nullable: false),
                etag = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                last_modified = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                next_fetch_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                consecutive_failures = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_sources", x => x.id);
            });

    private static void CreateSeenEntriesTable(MigrationBuilder migrationBuilder) =>
        migrationBuilder.CreateTable(
            name: "seen_entries",
            schema: "ingestion",
            columns: table => new
            {
                source_id = table.Column<Guid>(type: "uuid", nullable: false),
                external_id = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                content_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                first_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                last_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_seen_entries", x => new { x.source_id, x.external_id });
                table.ForeignKey(
                    name: "FK_seen_entries_sources_source_id",
                    column: x => x.source_id,
                    principalSchema: "ingestion",
                    principalTable: "sources",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });
}
