using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AriadnevFeed.Infrastructure.Feed.Migrations;

/// <inheritdoc />
public partial class CreateFeedSchema : Migration
{
    private static readonly string[] ListedAtIdColumns = ["listed_at", "id"];
    private static readonly string[] SourceExternalIdColumns = ["source_id", "external_id"];

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.EnsureSchema(name: "feed");
        CreateSourcesTable(migrationBuilder);
        CreateItemsTable(migrationBuilder);

        migrationBuilder.CreateIndex(
            name: "IX_items_listed_at_id",
            schema: "feed",
            table: "items",
            columns: ListedAtIdColumns,
            descending: Array.Empty<bool>());

        migrationBuilder.CreateIndex(
            name: "IX_items_source_id_external_id",
            schema: "feed",
            table: "items",
            columns: SourceExternalIdColumns,
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.DropTable(name: "items", schema: "feed");
        migrationBuilder.DropTable(name: "sources", schema: "feed");
    }

    private static void CreateSourcesTable(MigrationBuilder migrationBuilder) =>
        migrationBuilder.CreateTable(
            name: "sources",
            schema: "feed",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                key = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                site_url = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_sources", x => x.id);
            });

    private static void CreateItemsTable(MigrationBuilder migrationBuilder) =>
        migrationBuilder.CreateTable(
            name: "items",
            schema: "feed",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                source_id = table.Column<Guid>(type: "uuid", nullable: false),
                external_id = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                title = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                original_url = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                excerpt = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                language = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                published_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                listed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                content_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                observed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_items", x => x.id);
                table.ForeignKey(
                    name: "FK_items_sources_source_id",
                    column: x => x.source_id,
                    principalSchema: "feed",
                    principalTable: "sources",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });
}
