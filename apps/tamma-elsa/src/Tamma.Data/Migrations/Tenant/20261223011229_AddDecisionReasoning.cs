using System;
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
            migrationBuilder.AddColumn<DateTime>(
                name: "DecisionAppliedAt",
                table: "channel_outbox",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DecisionKind",
                table: "channel_outbox",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DecisionReasoning",
                table: "channel_outbox",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DecisionAppliedAt",
                table: "channel_outbox");

            migrationBuilder.DropColumn(
                name: "DecisionKind",
                table: "channel_outbox");

            migrationBuilder.DropColumn(
                name: "DecisionReasoning",
                table: "channel_outbox");
        }
    }
}
