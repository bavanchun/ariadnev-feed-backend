using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AriadnevFeed.Infrastructure.Repositories.Migrations;

/// <inheritdoc />
public partial class AddRankingQueryIndexes : Migration
{
    private static readonly string[] SnapshotDateRepositoryIdColumns = ["snapshot_date", "repository_id"];
    private static readonly string[] IncludedColumns = ["stars"];

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        // Created on the partitioned table, so every partition has it, including those made later.
        migrationBuilder.CreateIndex(
                name: "IX_star_snapshots_snapshot_date_repository_id",
                schema: "repositories",
                table: "star_snapshots",
                columns: SnapshotDateRepositoryIdColumns)
            .Annotation("Npgsql:IndexInclude", IncludedColumns);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.DropIndex(
            name: "IX_star_snapshots_snapshot_date_repository_id",
            schema: "repositories",
            table: "star_snapshots");
    }
}
