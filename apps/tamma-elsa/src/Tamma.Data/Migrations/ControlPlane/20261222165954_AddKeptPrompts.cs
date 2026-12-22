using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tamma.Data.Migrations.ControlPlane
{
    /// <summary>
    /// The API's kept copy of the prompt store. Hand-written with IF NOT EXISTS, like <see cref="AddDataKeys"/>: the
    /// tables are not in the startup DROP list, so this runs again on a database that already has them.
    /// </summary>
    public partial class AddKeptPrompts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                CREATE TABLE IF NOT EXISTS kept_prompt_sets (
                    "Store" character varying(64) NOT NULL,
                    "Seq" bigint NOT NULL,
                    "PayloadSha256" character varying(64) NOT NULL,
                    "Envelope" text NOT NULL,
                    CONSTRAINT "PK_kept_prompt_sets" PRIMARY KEY ("Store")
                );

                CREATE TABLE IF NOT EXISTS kept_prompts (
                    "Sha256" character varying(64) NOT NULL,
                    "Content" bytea NOT NULL,
                    CONSTRAINT "PK_kept_prompts" PRIMARY KEY ("Sha256")
                );
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TABLE IF EXISTS kept_prompt_sets; DROP TABLE IF EXISTS kept_prompts;");
        }
    }
}
