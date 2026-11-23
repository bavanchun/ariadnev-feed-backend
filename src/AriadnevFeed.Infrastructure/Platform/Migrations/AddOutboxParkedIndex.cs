using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AriadnevFeed.Infrastructure.Platform.Migrations
{
    /// <inheritdoc />
    public partial class AddOutboxParkedIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_outbox_messages_parked_at",
                schema: "platform",
                table: "outbox_messages",
                column: "parked_at",
                filter: "parked_at IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_outbox_messages_parked_at",
                schema: "platform",
                table: "outbox_messages");
        }
    }
}
