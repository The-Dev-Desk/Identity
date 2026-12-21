using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Identity.Infrastructure.Persistence.Database.Migrations;

/// <summary>Records the completion time needed to apply the organization deletion-marker retention policy.</summary>
[DbContext(typeof(IdentityDbContext))]
[Migration("20261220090000_OrganizationDeletionMarkerCompletionTime")]
public sealed class OrganizationDeletionMarkerCompletionTime : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "CompletedAt",
            table: "OrganizationDeletionMarkers",
            type: "datetimeoffset",
            nullable: true);

        migrationBuilder.Sql("""
            ALTER TABLE dbo.OrganizationDeletionMarkers
                ADD CONSTRAINT DF_OrganizationDeletionMarkers_CompletedAt
                DEFAULT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') FOR CompletedAt;
            """);

        migrationBuilder.CreateIndex(
            name: "IX_OrganizationDeletionMarkers_CompletedAt",
            table: "OrganizationDeletionMarkers",
            column: "CompletedAt");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            IF EXISTS (SELECT 1 FROM dbo.OrganizationDeletionMarkers WHERE CompletedAt IS NOT NULL)
                THROW 51450, 'Organization deletion completion history cannot be downgraded.', 1;
            """);
        migrationBuilder.DropIndex(
            name: "IX_OrganizationDeletionMarkers_CompletedAt",
            table: "OrganizationDeletionMarkers");
        migrationBuilder.Sql("ALTER TABLE dbo.OrganizationDeletionMarkers DROP CONSTRAINT DF_OrganizationDeletionMarkers_CompletedAt;");
        migrationBuilder.DropColumn(
            name: "CompletedAt",
            table: "OrganizationDeletionMarkers");
    }
}
