using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Identity.Infrastructure.Persistence.Database.Migrations;

/// <summary>Allows the audit cleanup operator to use the recovery barrier and generation fence.</summary>
[DbContext(typeof(IdentityDbContext))]
[Migration("20261220130000_CoordinatedAuditCleanup")]
public sealed class CoordinatedAuditCleanup : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""
            GRANT EXECUTE ON dbo.usp_AcquireDeletionRecoveryBarrier TO AuditCleanupOperator;
            GRANT EXECUTE ON dbo.usp_AssertDeletionRecoveryGeneration TO AuditCleanupOperator;
            """);

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""
            REVOKE EXECUTE ON dbo.usp_AssertDeletionRecoveryGeneration FROM AuditCleanupOperator;
            REVOKE EXECUTE ON dbo.usp_AcquireDeletionRecoveryBarrier FROM AuditCleanupOperator;
            """);
}
