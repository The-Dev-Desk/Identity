using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Identity.Infrastructure.Persistence.Database.Migrations;

/// <summary>Allows the hold operator to verify the recovery generation while holding its barrier.</summary>
[DbContext(typeof(IdentityDbContext))]
[Migration("20261220110000_AuditHoldRecoveryGeneration")]
public sealed class AuditHoldRecoveryGeneration : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("GRANT EXECUTE ON dbo.usp_AssertDeletionRecoveryGeneration TO AuditHoldOperator;");

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("REVOKE EXECUTE ON dbo.usp_AssertDeletionRecoveryGeneration FROM AuditHoldOperator;");
}
