using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Identity.Infrastructure.Persistence.Database.Migrations;

/// <summary>Persists the restore generation used to reject stale deletion workers after recovery.</summary>
[DbContext(typeof(IdentityDbContext))]
[Migration("20261220100000_DeletionRecoveryGeneration")]
public sealed class DeletionRecoveryGeneration : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE dbo.DeletionRecoveryState (
                Id tinyint NOT NULL CONSTRAINT PK_DeletionRecoveryState PRIMARY KEY,
                Generation bigint NOT NULL,
                CONSTRAINT CK_DeletionRecoveryState_Singleton CHECK (Id = 1),
                CONSTRAINT CK_DeletionRecoveryState_Generation CHECK (Generation >= 0)
            );
            INSERT dbo.DeletionRecoveryState (Id, Generation) VALUES (1, 0);
            """);

        migrationBuilder.Sql("""
            CREATE PROCEDURE dbo.usp_AssertDeletionRecoveryGeneration @ExpectedGeneration bigint
            WITH EXECUTE AS OWNER
            AS
            BEGIN
                SET NOCOUNT ON;
                IF @ExpectedGeneration IS NULL OR @ExpectedGeneration < 0
                    THROW 51460, 'The deletion recovery generation is invalid.', 1;
                IF ISNULL(APPLOCK_MODE(N'public', N'Identity.AuditRetention', N'Session'), N'') <> N'Exclusive'
                    THROW 51461, 'The deletion recovery barrier is not held by this session.', 1;
                DECLARE @actualGeneration bigint;
                SELECT @actualGeneration = Generation FROM dbo.DeletionRecoveryState WHERE Id = 1;
                IF @actualGeneration IS NULL OR @actualGeneration <> @ExpectedGeneration
                    THROW 51462, 'The host deletion recovery generation is stale.', 1;
                SELECT CONVERT(bit, 1);
            END
            """);

        migrationBuilder.Sql("""
            CREATE PROCEDURE dbo.usp_SetDeletionRecoveryGeneration @Generation bigint
            WITH EXECUTE AS OWNER
            AS
            BEGIN
                SET NOCOUNT ON;
                SET XACT_ABORT ON;
                IF @@TRANCOUNT <> 0 OR (2 & @@OPTIONS) = 2
                    THROW 51463, 'Updating the deletion recovery generation requires an independent session.', 1;
                IF @Generation IS NULL OR @Generation < 0
                    THROW 51460, 'The deletion recovery generation is invalid.', 1;
                IF ISNULL(APPLOCK_MODE(N'public', N'Identity.AuditRetention', N'Session'), N'') <> N'Exclusive'
                    THROW 51461, 'The deletion recovery barrier is not held by this session.', 1;
                DECLARE @actualGeneration bigint;
                SELECT @actualGeneration = Generation FROM dbo.DeletionRecoveryState WITH (UPDLOCK, HOLDLOCK) WHERE Id = 1;
                IF @actualGeneration IS NULL OR @Generation < @actualGeneration
                    THROW 51464, 'The deletion recovery generation cannot move backwards.', 1;
                IF @Generation > @actualGeneration
                    UPDATE dbo.DeletionRecoveryState SET Generation = @Generation WHERE Id = 1;
                SELECT @Generation;
            END
            """);

        migrationBuilder.Sql("""
            CREATE ROLE DeletionRecoveryOperator AUTHORIZATION dbo;
            GRANT EXECUTE ON dbo.usp_AcquireDeletionRecoveryBarrier TO DeletionRecoveryOperator;
            GRANT EXECUTE ON dbo.usp_SetDeletionRecoveryGeneration TO DeletionRecoveryOperator;
            GRANT EXECUTE ON dbo.usp_AssertDeletionRecoveryGeneration TO DeletionRecoveryOperator;
            """);

        foreach (var role in new[]
        {
            "CoreRuntime", "WorkerRuntime", "ProviderLogRuntime", "OrganizationDeletionRuntime",
            "OrganizationDeletionRecoveryRuntime", "AccountDeletionRuntime", "AccountDeletionRecoveryRuntime"
        })
            migrationBuilder.Sql($"""
                GRANT EXECUTE ON dbo.usp_AssertDeletionRecoveryGeneration TO [{role}];
                DENY SELECT, INSERT, UPDATE, DELETE, ALTER, TAKE OWNERSHIP ON dbo.DeletionRecoveryState TO [{role}];
                DENY EXECUTE ON dbo.usp_SetDeletionRecoveryGeneration TO [{role}];
                """);

        migrationBuilder.Sql("""
            DENY SELECT, INSERT, UPDATE, DELETE, ALTER, TAKE OWNERSHIP ON dbo.DeletionRecoveryState TO DeletionRecoveryOperator;
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""
            IF EXISTS (SELECT 1 FROM dbo.DeletionRecoveryState WHERE Generation <> 0)
                THROW 51465, 'Deletion recovery generation history cannot be downgraded.', 1;
            DROP PROCEDURE dbo.usp_SetDeletionRecoveryGeneration;
            DROP PROCEDURE dbo.usp_AssertDeletionRecoveryGeneration;
            DROP TABLE dbo.DeletionRecoveryState;
            DROP ROLE DeletionRecoveryOperator;
            """);
}
