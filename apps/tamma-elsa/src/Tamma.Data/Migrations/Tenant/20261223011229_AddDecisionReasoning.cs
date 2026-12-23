using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tamma.Data.Migrations.Tenant
{
    /// <inheritdoc />
    public partial class AddDecisionReasoning : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DecisionReasoning",
                table: "channel_outbox",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DecisionReference",
                table: "channel_outbox",
                type: "text",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_channel_outbox_decision_reference",
                table: "channel_outbox",
                column: "DecisionReference");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_channel_outbox_decision_reference",
                table: "channel_outbox");

            migrationBuilder.DropColumn(
                name: "DecisionReasoning",
                table: "channel_outbox");

            migrationBuilder.DropColumn(
                name: "DecisionReference",
                table: "channel_outbox");
        }
    }
}
