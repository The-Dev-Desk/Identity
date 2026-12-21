using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Identity.Infrastructure.Persistence.Database.Migrations;

/// <summary>Provides a conservative hold barrier for coordinated local development deletion.</summary>
[DbContext(typeof(IdentityDbContext))]
[Migration("20261220050000_DevelopmentDeletionHoldGuard")]
public sealed class DevelopmentDeletionHoldGuard : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        var procedure = """
            CREATE PROCEDURE dbo.usp_AcquireDevelopmentDeletionHoldGuard
            AS
            BEGIN
                SET NOCOUNT ON;
                IF @@TRANCOUNT <> 0 OR (2 & @@OPTIONS) = 2
                    THROW 51420, 'The development hold guard requires an independent session.', 1;
                DECLARE @lock int;
                EXEC @lock = sys.sp_getapplock @Resource = N'Identity.AuditRetention', @LockMode = 'Exclusive',
                    @LockOwner = 'Session', @LockTimeout = 30000, @DbPrincipal = 'public';
                IF @lock < 0 THROW 51421, 'Could not acquire the development deletion hold guard.', 1;
                IF EXISTS (SELECT 1 FROM dbo.AuditLegalHolds WHERE ReleasedAt IS NULL)
                BEGIN
                    EXEC sys.sp_releaseapplock @Resource = N'Identity.AuditRetention',
                        @LockOwner = 'Session', @DbPrincipal = 'public';
                    THROW 51422, 'A registered hold blocks development deletion.', 1;
                END
                SELECT CONVERT(bit, 1);
            END
            """;
        migrationBuilder.Sql($"EXEC(N'{procedure.Replace("'", "''", StringComparison.Ordinal)}');");
        migrationBuilder.Sql("""
            GRANT EXECUTE ON dbo.usp_AcquireDevelopmentDeletionHoldGuard TO AccountDeletionRuntime;
            GRANT EXECUTE ON dbo.usp_AcquireDevelopmentDeletionHoldGuard TO OrganizationDeletionRuntime;
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP PROCEDURE dbo.usp_AcquireDevelopmentDeletionHoldGuard;");
}
