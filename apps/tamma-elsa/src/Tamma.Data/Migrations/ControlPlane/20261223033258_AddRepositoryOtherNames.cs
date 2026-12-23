using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tamma.Data.Migrations.ControlPlane
{
    /// <summary>
    /// The names a repository had before, one row for each of the platform's ids, and a row for every
    /// repository already connected through GitHub. IF NOT EXISTS for the reason in <see cref="AddKeptPrompts"/>.
    /// </summary>
    public partial class AddRepositoryOtherNames : Migration
    {
        /// <summary>
        /// Rows with the same id become one: the restricted one when they differ, with all their names. Rows
        /// that are equally visible keep the grants that both have, at the lower level.
        /// </summary>
        private const string MergeSql = """
            DO $$
            DECLARE
                kept repositories%ROWTYPE;
                twin repositories%ROWTYPE;
            BEGIN
                LOOP
                    SELECT r.* INTO kept FROM repositories r
                    WHERE coalesce(r."ExternalId", '') <> '' AND EXISTS (
                        SELECT 1 FROM repositories o
                        WHERE o."TenantId" = r."TenantId" AND o."PlatformKind" = r."PlatformKind" AND o."ExternalId" = r."ExternalId" AND o."Id" <> r."Id")
                    ORDER BY (r."Visibility" = 'restricted') DESC, r."UpdatedAt" DESC, r."Id"
                    LIMIT 1;
                    EXIT WHEN NOT FOUND;

                    FOR twin IN SELECT o.* FROM repositories o
                        WHERE o."TenantId" = kept."TenantId" AND o."PlatformKind" = kept."PlatformKind" AND o."ExternalId" = kept."ExternalId" AND o."Id" <> kept."Id"
                    LOOP
                        IF twin."Visibility" = kept."Visibility" THEN
                            DELETE FROM repo_access_grants g WHERE g."RepositoryId" = kept."Id" AND NOT EXISTS (
                                SELECT 1 FROM repo_access_grants t WHERE t."RepositoryId" = twin."Id"
                                    AND t."UserId" IS NOT DISTINCT FROM g."UserId" AND t."TeamId" IS NOT DISTINCT FROM g."TeamId");
                            UPDATE repo_access_grants g SET "AccessLevel" = t."AccessLevel", "UpdatedAt" = now()
                            FROM repo_access_grants t
                            WHERE g."RepositoryId" = kept."Id" AND t."RepositoryId" = twin."Id"
                                AND t."UserId" IS NOT DISTINCT FROM g."UserId" AND t."TeamId" IS NOT DISTINCT FROM g."TeamId"
                                AND array_position(ARRAY['read','contribute','admin'], t."AccessLevel"::text)
                                    < array_position(ARRAY['read','contribute','admin'], g."AccessLevel"::text);
                        END IF;
                        UPDATE repositories r SET
                            "OtherNames" = ARRAY(
                                SELECT DISTINCT n FROM unnest(r."OtherNames" || twin."OtherNames" || lower(twin."RepoFullName")) n
                                WHERE n <> lower(r."RepoFullName")),
                            "DeletedAt" = CASE WHEN twin."DeletedAt" IS NULL THEN NULL ELSE r."DeletedAt" END,
                            "UpdatedAt" = now()
                        WHERE r."Id" = kept."Id";
                        DELETE FROM repositories r WHERE r."Id" = twin."Id";
                    END LOOP;
                END LOOP;
            END $$;
            """;

        /// <summary>
        /// Registers the connected repositories one by one, as <c>RepoAccessRepository.ConnectRepoAsync</c>
        /// does: found by GitHub's id, else by name on a row without one (the restricted row first); a row of
        /// another repository gives the name up and keeps it among its other names. No visibility changes.
        /// </summary>
        private const string RegisterConnectedSql = """
            DO $$
            DECLARE
                c record;
                found_id uuid;
            BEGIN
                FOR c IN
                    SELECT * FROM (
                        SELECT DISTINCT ON (i."TenantId", r."RepoId")
                            i."TenantId" AS tenant_id, r."RepoId"::text AS external_id, r."RepoFullName" AS name, r."UpdatedAt" AS updated_at
                        FROM github_installation_repos r
                        JOIN github_installations i ON i."Id" = r."InstallationEntityId"
                        WHERE i."TenantId" IS NOT NULL AND r."IsActive"
                        ORDER BY i."TenantId", r."RepoId", r."UpdatedAt" DESC
                    ) latest ORDER BY updated_at, external_id
                LOOP
                    SELECT r."Id" INTO found_id FROM repositories r
                    WHERE r."TenantId" = c.tenant_id AND r."PlatformKind" = 'github'
                        AND (r."ExternalId" = c.external_id OR (coalesce(r."ExternalId", '') = '' AND lower(r."RepoFullName") = lower(c.name)))
                    ORDER BY (r."ExternalId" IS NOT DISTINCT FROM c.external_id) DESC, (r."DeletedAt" IS NULL) DESC,
                        (r."Visibility" = 'restricted') DESC, r."Id"
                    LIMIT 1;

                    UPDATE repositories r SET
                        "OtherNames" = CASE WHEN lower(c.name) = ANY (r."OtherNames") THEN r."OtherNames" ELSE r."OtherNames" || lower(c.name) END,
                        "RepoFullName" = left(r."RepoFullName", 222) || '~' || replace(r."Id"::text, '-', ''),
                        "UpdatedAt" = now()
                    WHERE r."TenantId" = c.tenant_id AND r."PlatformKind" = 'github'
                        AND lower(r."RepoFullName") = lower(c.name) AND r."Id" IS DISTINCT FROM found_id;

                    IF found_id IS NULL THEN
                        INSERT INTO repositories ("Id", "TenantId", "PlatformKind", "RepoFullName", "ExternalId", "Visibility", "CreatedAt", "UpdatedAt")
                        VALUES (gen_random_uuid(), c.tenant_id, 'github', c.name, c.external_id, 'tenant', now(), now());
                    ELSE
                        UPDATE repositories r SET
                            "OtherNames" = CASE
                                WHEN lower(r."RepoFullName") = lower(c.name) THEN r."OtherNames"
                                WHEN right(r."RepoFullName", 33) = '~' || replace(r."Id"::text, '-', '') THEN array_remove(r."OtherNames", lower(c.name))
                                ELSE array_append(array_remove(array_remove(r."OtherNames", lower(c.name)), lower(r."RepoFullName")), lower(r."RepoFullName")) END,
                            "RepoFullName" = c.name, "ExternalId" = c.external_id, "DeletedAt" = NULL, "UpdatedAt" = now()
                        WHERE r."Id" = found_id;
                    END IF;
                END LOOP;
            END $$;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                ALTER TABLE repositories ADD COLUMN IF NOT EXISTS "OtherNames" text[] NOT NULL DEFAULT '{}'::text[];
                """);
            migrationBuilder.Sql(MergeSql);
            migrationBuilder.Sql(RegisterConnectedSql);
            migrationBuilder.Sql("""
                CREATE UNIQUE INDEX IF NOT EXISTS "IX_repositories_TenantId_PlatformKind_ExternalId"
                    ON repositories ("TenantId", "PlatformKind", "ExternalId")
                    WHERE "ExternalId" IS NOT NULL AND "ExternalId" <> '';
                """);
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
