using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tamma.Data.Migrations.Tenant
{
    /// <summary>
    /// The repository a document is about, saved with it, and an index for each event tag that access
    /// checks look up (<c>EventRepository.ListByTagAsync</c>). The indexes are on an expression the EF
    /// model cannot express, so they are SQL here, as <c>AddDomainEventsCorrelationIdIndex</c>'s is.
    /// </summary>
    public partial class AddDocumentRepository : Migration
    {
        private static readonly string[] LookedUpTags = ["sessionId", "escalationId", "workflowInstanceId"];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "repository",
                table: "document_instances",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            foreach (var tag in LookedUpTags)
                migrationBuilder.Sql($"""
                    CREATE INDEX IF NOT EXISTS ix_domain_events_tags_{tag.ToLowerInvariant()}
                      ON domain_events (("Tags"->>'{tag}')) WHERE ("Tags"->>'{tag}') IS NOT NULL;
                    """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            foreach (var tag in LookedUpTags)
                migrationBuilder.Sql($"DROP INDEX IF EXISTS ix_domain_events_tags_{tag.ToLowerInvariant()};");

            migrationBuilder.DropColumn(
                name: "repository",
                table: "document_instances");
        }
    }
}
