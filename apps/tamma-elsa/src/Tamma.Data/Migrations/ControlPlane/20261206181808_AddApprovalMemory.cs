using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tamma.Data.Migrations.ControlPlane
{
    /// <summary>
    /// Approval memory (port of tamma-desktop #581): the shape of each tool-loop ask on
    /// <c>action_authorizations</c>, and the <c>approval_memory</c> table of remembered answers.
    /// <para><b>Idempotent hand-written SQL, the same posture as <see cref="AddAuthorizationScope"/>.</b>
    /// <c>action_authorizations</c> and <c>approval_memory</c> are excluded from the startup DROP
    /// list (governance decisions a person made), so this migration re-runs against a database
    /// where the columns and the table may already exist while the migration history is rebuilt.
    /// The model-diff <c>AddColumn</c>/<c>CreateTable</c> would die with 42701/42P07 on the
    /// second deploy. No FK to a wiped table (tenants, users). The snapshot stays authoritative for EF.</para>
    /// </summary>
    public partial class AddApprovalMemory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                ALTER TABLE action_authorizations
                    ADD COLUMN IF NOT EXISTS "ShapeDisplay" character varying(500) NULL,
                    ADD COLUMN IF NOT EXISTS "ShapeKey" character varying(80) NULL;

                CREATE TABLE IF NOT EXISTS approval_memory (
                    "Id" uuid NOT NULL DEFAULT gen_random_uuid(),
                    "TenantId" uuid NULL,
                    "UserId" uuid NULL,
                    "ShapeKey" character varying(80) NOT NULL,
                    "ShapeDisplay" character varying(500) NOT NULL,
                    "ActionKey" character varying(200) NOT NULL,
                    "Decision" character varying(16) NOT NULL,
                    "DecidedByUserId" uuid NOT NULL,
                    "FromAuthorizationId" uuid NULL,
                    "CreatedAtUtc" timestamp with time zone NOT NULL DEFAULT now(),
                    "RemovedAtUtc" timestamp with time zone NULL,
                    "RemovedBy" character varying(16) NULL,
                    "RemovedByUserId" uuid NULL,
                    CONSTRAINT "PK_approval_memory" PRIMARY KEY ("Id"),
                    CONSTRAINT ck_approval_memory_decision CHECK ("Decision" IN ('allow','refuse')),
                    CONSTRAINT ck_approval_memory_principal CHECK (num_nonnulls("TenantId", "UserId") <= 1),
                    CONSTRAINT ck_approval_memory_removed_by CHECK ("RemovedBy" IS NULL OR "RemovedBy" IN ('person','replaced'))
                );

                CREATE UNIQUE INDEX IF NOT EXISTS ux_approval_memory_active
                    ON approval_memory ("TenantId", "UserId", "ShapeKey")
                    NULLS NOT DISTINCT
                    WHERE "RemovedAtUtc" IS NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TABLE IF EXISTS approval_memory;
                ALTER TABLE action_authorizations
                    DROP COLUMN IF EXISTS "ShapeDisplay",
                    DROP COLUMN IF EXISTS "ShapeKey";
                """);
        }
    }
}
