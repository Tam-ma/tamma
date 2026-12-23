using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tamma.Data.Migrations.ControlPlane
{
    /// <summary>
    /// The names a repository had before, and a row for every repository already connected through GitHub.
    /// IF NOT EXISTS for the reason in <see cref="AddKeptPrompts"/>.
    /// </summary>
    public partial class AddRepositoryOtherNames : Migration
    {
        /// <summary>
        /// Registers the connected repositories that have no row. Existing rows keep their visibility: one
        /// without GitHub's id gets it by name (the restricted one, when names differ only in case), and one
        /// connected under another name keeps both names. Changes nothing the second time.
        /// </summary>
        public const string RegisterConnectedSql = """
            WITH connected AS (
                SELECT DISTINCT ON (i."TenantId", r."RepoId")
                    i."TenantId", r."RepoId"::text AS external_id, r."RepoFullName" AS name
                FROM github_installation_repos r
                JOIN github_installations i ON i."Id" = r."InstallationEntityId"
                WHERE i."TenantId" IS NOT NULL AND r."IsActive"
                ORDER BY i."TenantId", r."RepoId", r."UpdatedAt" DESC
            ), matched AS (
                SELECT DISTINCT ON (c."TenantId", c.external_id) p."Id", c.external_id
                FROM connected c
                JOIN repositories p ON p."TenantId" = c."TenantId" AND p."PlatformKind" = 'github'
                    AND lower(p."RepoFullName") = lower(c.name) AND coalesce(p."ExternalId", '') = ''
                WHERE NOT EXISTS (
                    SELECT 1 FROM repositories o
                    WHERE o."TenantId" = c."TenantId" AND o."PlatformKind" = 'github' AND o."ExternalId" = c.external_id)
                ORDER BY c."TenantId", c.external_id, (p."Visibility" = 'restricted') DESC, p."Id"
            )
            UPDATE repositories p SET "ExternalId" = m.external_id, "UpdatedAt" = now()
            FROM matched m WHERE p."Id" = m."Id";

            UPDATE repositories p SET "OtherNames" = p."OtherNames" || c.names, "UpdatedAt" = now()
            FROM (
                SELECT p2."Id", array_agg(DISTINCT lower(r."RepoFullName")) AS names
                FROM github_installation_repos r
                JOIN github_installations i ON i."Id" = r."InstallationEntityId"
                JOIN repositories p2 ON p2."TenantId" = i."TenantId" AND p2."PlatformKind" = 'github' AND p2."ExternalId" = r."RepoId"::text
                WHERE r."IsActive" AND lower(r."RepoFullName") <> lower(p2."RepoFullName")
                    AND NOT lower(r."RepoFullName") = ANY (p2."OtherNames")
                GROUP BY p2."Id"
            ) c
            WHERE p."Id" = c."Id";

            INSERT INTO repositories ("Id", "TenantId", "PlatformKind", "RepoFullName", "ExternalId", "Visibility", "CreatedAt", "UpdatedAt")
            SELECT DISTINCT ON (i."TenantId", r."RepoId")
                gen_random_uuid(), i."TenantId", 'github', r."RepoFullName", r."RepoId"::text, 'tenant', now(), now()
            FROM github_installation_repos r
            JOIN github_installations i ON i."Id" = r."InstallationEntityId"
            WHERE i."TenantId" IS NOT NULL AND r."IsActive"
                AND NOT EXISTS (
                    SELECT 1 FROM repositories p
                    WHERE p."TenantId" = i."TenantId" AND p."PlatformKind" = 'github'
                        AND (p."ExternalId" = r."RepoId"::text OR lower(p."RepoFullName") = lower(r."RepoFullName")))
            ORDER BY i."TenantId", r."RepoId", r."UpdatedAt" DESC
            ON CONFLICT DO NOTHING;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                ALTER TABLE repositories ADD COLUMN IF NOT EXISTS "OtherNames" text[] NOT NULL DEFAULT '{}'::text[];
                CREATE INDEX IF NOT EXISTS "IX_repositories_TenantId_PlatformKind_ExternalId"
                    ON repositories ("TenantId", "PlatformKind", "ExternalId");
                """);
            migrationBuilder.Sql(RegisterConnectedSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP INDEX IF EXISTS "IX_repositories_TenantId_PlatformKind_ExternalId";
                ALTER TABLE repositories DROP COLUMN IF EXISTS "OtherNames";
                """);
        }
    }
}
