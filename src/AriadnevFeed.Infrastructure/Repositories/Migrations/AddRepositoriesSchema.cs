using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AriadnevFeed.Infrastructure.Repositories.Migrations;

/// <inheritdoc />
public partial class AddRepositoriesSchema : Migration
{
    private static readonly string[] JobRunKeyColumns = ["job", "run_key"];
    private static readonly string[] RepositoryIdRunIdColumns = ["repository_id", "run_id"];
    private static readonly string[] RunIdRankColumns = ["run_id", "rank"];
    private static readonly string[] PeriodAsOfColumns = ["period", "as_of"];
    private static readonly string[] StateLastSnapshotOnColumns = ["state", "last_snapshot_on"];
    private static readonly string[] RepositoryIdSnapshotDateColumns = ["repository_id", "snapshot_date"];

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.EnsureSchema(name: "repositories");
        CreateRepositoriesTable(migrationBuilder);
        CreateRepositoryAliasesTable(migrationBuilder);
        CreateStarSnapshotsTable(migrationBuilder);
        CreateJobRunsTable(migrationBuilder);
        CreateRankingRunsTable(migrationBuilder);
        CreateRankingEntriesTable(migrationBuilder);
        CreateRankingPublicationsTable(migrationBuilder);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.DropTable(name: "job_runs", schema: "repositories");
        migrationBuilder.DropTable(name: "ranking_entries", schema: "repositories");
        migrationBuilder.DropTable(name: "ranking_publications", schema: "repositories");
        migrationBuilder.DropTable(name: "repository_aliases", schema: "repositories");
        migrationBuilder.DropTable(name: "star_snapshots", schema: "repositories");
        migrationBuilder.DropTable(name: "ranking_runs", schema: "repositories");
        migrationBuilder.DropTable(name: "repositories", schema: "repositories");
    }

    private static void CreateRepositoriesTable(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "repositories",
            schema: "repositories",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                github_node_id = table.Column<string>(type: "text", nullable: false),
                owner = table.Column<string>(type: "text", nullable: false),
                name = table.Column<string>(type: "text", nullable: false),
                full_name_key = table.Column<string>(type: "text", nullable: false),
                description = table.Column<string>(type: "text", nullable: true),
                primary_language = table.Column<string>(type: "text", nullable: true),
                topics = table.Column<string[]>(type: "text[]", nullable: false),
                licence_spdx = table.Column<string>(type: "text", nullable: true),
                homepage = table.Column<string>(type: "text", nullable: true),
                is_fork = table.Column<bool>(type: "boolean", nullable: false),
                is_archived = table.Column<bool>(type: "boolean", nullable: false),
                stars = table.Column<int>(type: "integer", nullable: false),
                forks = table.Column<int>(type: "integer", nullable: false),
                github_created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                first_tracked_on = table.Column<DateOnly>(type: "date", nullable: false),
                last_snapshot_on = table.Column<DateOnly>(type: "date", nullable: true),
                state = table.Column<string>(type: "text", nullable: false),
                state_changed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                discovered_via = table.Column<string>(type: "text", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_repositories", x => x.id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_repositories_full_name_key",
            schema: "repositories",
            table: "repositories",
            column: "full_name_key",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_repositories_github_node_id",
            schema: "repositories",
            table: "repositories",
            column: "github_node_id",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_repositories_state_last_snapshot_on",
            schema: "repositories",
            table: "repositories",
            columns: StateLastSnapshotOnColumns);
    }

    private static void CreateRepositoryAliasesTable(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "repository_aliases",
            schema: "repositories",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                full_name_key = table.Column<string>(type: "text", nullable: false),
                repository_id = table.Column<Guid>(type: "uuid", nullable: false),
                retired_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_repository_aliases", x => x.id);
                table.ForeignKey(
                    name: "FK_repository_aliases_repositories_repository_id",
                    column: x => x.repository_id,
                    principalSchema: "repositories",
                    principalTable: "repositories",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "IX_repository_aliases_full_name_key",
            schema: "repositories",
            table: "repository_aliases",
            column: "full_name_key",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_repository_aliases_repository_id",
            schema: "repositories",
            table: "repository_aliases",
            column: "repository_id");
    }

    private static void CreateStarSnapshotsTable(MigrationBuilder migrationBuilder)
    {
        // Written as SQL because EF cannot declare partitioning. The columns, key and constraint names are
        // those the model expects, so the model snapshot stays accurate. A unique key on a partitioned
        // table has to contain the partition column.
        migrationBuilder.Sql(
            """
            CREATE TABLE repositories.star_snapshots (
                id uuid NOT NULL,
                snapshot_date date NOT NULL,
                repository_id uuid NOT NULL,
                captured_at timestamp with time zone NOT NULL,
                stars integer NOT NULL,
                forks integer NOT NULL,
                CONSTRAINT "PK_star_snapshots" PRIMARY KEY (id, snapshot_date),
                CONSTRAINT "FK_star_snapshots_repositories_repository_id" FOREIGN KEY (repository_id)
                    REFERENCES repositories.repositories (id) ON DELETE RESTRICT
            ) PARTITION BY RANGE (snapshot_date);
            """);

        // One partition per UTC month, for the month in which the migration runs and the two after it.
        // There is no default partition, so a row for a month without one is refused.
        migrationBuilder.Sql(
            """
            DO $$
            DECLARE
                first_month date := date_trunc('month', now() AT TIME ZONE 'UTC')::date;
                month_start date;
            BEGIN
                FOR month_offset IN 0..2 LOOP
                    month_start := (first_month + make_interval(months => month_offset))::date;
                    EXECUTE format(
                        'CREATE TABLE repositories.%I PARTITION OF repositories.star_snapshots FOR VALUES FROM (%L) TO (%L)',
                        'star_snapshots_y' || to_char(month_start, 'YYYY') || 'm' || to_char(month_start, 'MM'),
                        month_start,
                        (month_start + make_interval(months => 1))::date);
                END LOOP;
            END
            $$;
            """);

        migrationBuilder.CreateIndex(
            name: "IX_star_snapshots_repository_id_snapshot_date",
            schema: "repositories",
            table: "star_snapshots",
            columns: RepositoryIdSnapshotDateColumns,
            unique: true);
    }

    private static void CreateJobRunsTable(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "job_runs",
            schema: "repositories",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                job = table.Column<string>(type: "text", nullable: false),
                run_key = table.Column<string>(type: "text", nullable: false),
                started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                heartbeat_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                finished_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                outcome = table.Column<string>(type: "text", nullable: true),
                detail = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_job_runs", x => x.id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_job_runs_job_run_key",
            schema: "repositories",
            table: "job_runs",
            columns: JobRunKeyColumns,
            unique: true);
    }

    private static void CreateRankingRunsTable(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "ranking_runs",
            schema: "repositories",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                period = table.Column<string>(type: "text", nullable: false),
                as_of = table.Column<DateOnly>(type: "date", nullable: false),
                baseline_date = table.Column<DateOnly>(type: "date", nullable: false),
                eligible_count = table.Column<int>(type: "integer", nullable: false),
                computed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ranking_runs", x => x.id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_ranking_runs_period_as_of",
            schema: "repositories",
            table: "ranking_runs",
            columns: PeriodAsOfColumns,
            unique: true);
    }

    private static void CreateRankingEntriesTable(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "ranking_entries",
            schema: "repositories",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                run_id = table.Column<Guid>(type: "uuid", nullable: false),
                rank = table.Column<int>(type: "integer", nullable: false),
                repository_id = table.Column<Guid>(type: "uuid", nullable: false),
                stars_start = table.Column<int>(type: "integer", nullable: false),
                stars_end = table.Column<int>(type: "integer", nullable: false),
                gain = table.Column<int>(type: "integer", nullable: false),
                growth_ratio = table.Column<decimal>(type: "numeric", nullable: true),
                previous_rank = table.Column<int>(type: "integer", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ranking_entries", x => x.id);
                table.ForeignKey(
                    name: "FK_ranking_entries_ranking_runs_run_id",
                    column: x => x.run_id,
                    principalSchema: "repositories",
                    principalTable: "ranking_runs",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_ranking_entries_repositories_repository_id",
                    column: x => x.repository_id,
                    principalSchema: "repositories",
                    principalTable: "repositories",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "IX_ranking_entries_repository_id_run_id",
            schema: "repositories",
            table: "ranking_entries",
            columns: RepositoryIdRunIdColumns);

        migrationBuilder.CreateIndex(
            name: "IX_ranking_entries_run_id_rank",
            schema: "repositories",
            table: "ranking_entries",
            columns: RunIdRankColumns,
            unique: true);
    }

    private static void CreateRankingPublicationsTable(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "ranking_publications",
            schema: "repositories",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                as_of = table.Column<DateOnly>(type: "date", nullable: false),
                periods = table.Column<string[]>(type: "text[]", nullable: false),
                published_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ranking_publications", x => x.id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_ranking_publications_as_of",
            schema: "repositories",
            table: "ranking_publications",
            column: "as_of",
            unique: true);
    }
}
