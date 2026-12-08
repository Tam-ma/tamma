using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tamma.Data.Migrations.ControlPlane
{
    /// <summary>
    /// Crypto-shredding data keys (<c>data_keys</c>): one wrapped key per tenant / user.
    /// <para><b>Idempotent hand-written SQL, the same posture as <see cref="AddApprovalMemory"/>.</b>
    /// <c>data_keys</c> is excluded from the startup DROP list (a wipe must never orphan
    /// encrypted rows that survive it), so this migration re-runs against a database where the
    /// table may already exist while the migration history is rebuilt. No FK to a wiped table.
    /// The snapshot stays authoritative for EF.</para>
    /// </summary>
    public partial class AddDataKeys : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                CREATE TABLE IF NOT EXISTS data_keys (
                    "Id" uuid NOT NULL DEFAULT gen_random_uuid(),
                    "ScopeType" character varying(16) NOT NULL,
                    "ScopeId" uuid NOT NULL,
                    "WrappedKey" bytea NULL,
                    "CreatedAt" timestamp with time zone NOT NULL,
                    "DestroyedAt" timestamp with time zone NULL,
                    CONSTRAINT "PK_data_keys" PRIMARY KEY ("Id"),
                    CONSTRAINT ck_data_keys_scope_type CHECK ("ScopeType" IN ('tenant','user'))
                );

                CREATE UNIQUE INDEX IF NOT EXISTS ux_data_keys_scope
                    ON data_keys ("ScopeType", "ScopeId");
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TABLE IF EXISTS data_keys;");
        }
    }
}
