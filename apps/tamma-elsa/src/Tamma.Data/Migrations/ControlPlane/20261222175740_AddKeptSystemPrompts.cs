using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tamma.Data.Migrations.ControlPlane
{
    /// <summary>
    /// Which files the store published as which role's system prompt. IF NOT EXISTS for the reason in <see cref="AddKeptPrompts"/>.
    /// </summary>
    public partial class AddKeptSystemPrompts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                CREATE TABLE IF NOT EXISTS kept_system_prompts (
                    "Store" character varying(64) NOT NULL,
                    "Role" character varying(64) NOT NULL,
                    "Sha256" character varying(64) NOT NULL,
                    CONSTRAINT "PK_kept_system_prompts" PRIMARY KEY ("Store", "Role", "Sha256")
                );
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TABLE IF EXISTS kept_system_prompts;");
        }
    }
}
