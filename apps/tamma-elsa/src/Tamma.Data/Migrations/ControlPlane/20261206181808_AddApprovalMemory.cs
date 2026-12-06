using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tamma.Data.Migrations.ControlPlane
{
    /// <inheritdoc />
    public partial class AddApprovalMemory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ShapeDisplay",
                table: "action_authorizations",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ShapeKey",
                table: "action_authorizations",
                type: "character varying(80)",
                maxLength: 80,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "approval_memory",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "gen_random_uuid()"),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: true),
                    UserId = table.Column<Guid>(type: "uuid", nullable: true),
                    ShapeKey = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    ShapeDisplay = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    ActionKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Decision = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    DecidedByUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    FromAuthorizationId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    RemovedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RemovedBy = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    RemovedByUserId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_approval_memory", x => x.Id);
                    table.CheckConstraint("ck_approval_memory_decision", "\"Decision\" IN ('allow','refuse')");
                    table.CheckConstraint("ck_approval_memory_principal", "num_nonnulls(\"TenantId\", \"UserId\") <= 1");
                    table.CheckConstraint("ck_approval_memory_removed_by", "\"RemovedBy\" IS NULL OR \"RemovedBy\" IN ('person','replaced')");
                });

            migrationBuilder.CreateIndex(
                name: "ux_approval_memory_active",
                table: "approval_memory",
                columns: new[] { "TenantId", "UserId", "ShapeKey" },
                unique: true,
                filter: "\"RemovedAtUtc\" IS NULL")
                .Annotation("Npgsql:NullsDistinct", false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "approval_memory");

            migrationBuilder.DropColumn(
                name: "ShapeDisplay",
                table: "action_authorizations");

            migrationBuilder.DropColumn(
                name: "ShapeKey",
                table: "action_authorizations");
        }
    }
}
