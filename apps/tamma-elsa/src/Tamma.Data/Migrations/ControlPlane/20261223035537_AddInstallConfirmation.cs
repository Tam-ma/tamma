using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tamma.Data.Migrations.ControlPlane
{
    /// <summary>
    /// Who installed the GitHub App, and which install links were used. IF NOT EXISTS for the reason in
    /// <see cref="AddKeptPrompts"/>.
    /// </summary>
    public partial class AddInstallConfirmation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                ALTER TABLE github_installations ADD COLUMN IF NOT EXISTS "InstalledByGitHubId" bigint;

                CREATE TABLE IF NOT EXISTS used_install_states (
                    "Nonce" character varying(64) NOT NULL,
                    "ExpiresAt" timestamp with time zone NOT NULL,
                    CONSTRAINT "PK_used_install_states" PRIMARY KEY ("Nonce")
                );
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TABLE IF EXISTS used_install_states;
                ALTER TABLE github_installations DROP COLUMN IF EXISTS "InstalledByGitHubId";
                """);
        }
    }
}
