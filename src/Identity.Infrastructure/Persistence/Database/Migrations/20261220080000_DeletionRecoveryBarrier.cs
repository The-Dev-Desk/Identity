using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Identity.Infrastructure.Persistence.Database.Migrations;

/// <summary>Allows recovery checks to serialize with deletion without blocking service startup on a legal hold.</summary>
[DbContext(typeof(IdentityDbContext))]
[Migration("20261220080000_DeletionRecoveryBarrier")]
public sealed class DeletionRecoveryBarrier : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE PROCEDURE dbo.usp_AcquireDeletionRecoveryBarrier
            AS
            BEGIN
                SET NOCOUNT ON;
                IF @@TRANCOUNT <> 0 OR (2 & @@OPTIONS) = 2
                    THROW 51440, 'The deletion recovery barrier requires an independent session.', 1;
                DECLARE @lock int;
                EXEC @lock = sys.sp_getapplock @Resource = N'Identity.AuditRetention', @LockMode = 'Exclusive',
                    @LockOwner = 'Session', @LockTimeout = 30000, @DbPrincipal = 'public';
                IF @lock < 0 THROW 51441, 'Could not acquire the deletion recovery barrier.', 1;
                SELECT CONVERT(bit, 1);
            END
            """);
        migrationBuilder.Sql("GRANT EXECUTE ON dbo.usp_AcquireDeletionRecoveryBarrier TO OrganizationDeletionRecoveryRuntime;");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP PROCEDURE dbo.usp_AcquireDeletionRecoveryBarrier;");
}
