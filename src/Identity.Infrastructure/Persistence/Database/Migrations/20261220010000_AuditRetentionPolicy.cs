using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Identity.Infrastructure.Persistence.Database.Migrations;

/// <summary>Stores an operator-selected audit retention policy and a non-enforcing hold registry.</summary>
[DbContext(typeof(IdentityDbContext))]
[Migration("20261220010000_AuditRetentionPolicy")]
public sealed class AuditRetentionPolicy : Migration
{
    internal const string SetPolicyProcedure = """
            CREATE OR ALTER PROCEDURE dbo.usp_SetAuditRetentionPolicy @Unit nvarchar(max), @Amount int, @Reason nvarchar(max)
            AS
            BEGIN
                SET NOCOUNT ON;
                SET XACT_ABORT ON;
                IF @@TRANCOUNT <> 0 OR (2 & @@OPTIONS) = 2 THROW 51400, 'An independent transaction with implicit transactions disabled is required.', 1;
                IF @Unit IS NULL OR @Amount IS NULL OR @Reason IS NULL OR LTRIM(RTRIM(@Reason)) = N''
                    OR DATALENGTH(@Reason) > 2000 OR NOT (
                        (@Unit COLLATE Latin1_General_100_BIN2 = N'days' AND DATALENGTH(@Unit) = 8 AND @Amount BETWEEN 90 AND 2555)
                        OR (@Unit COLLATE Latin1_General_100_BIN2 = N'months' AND DATALENGTH(@Unit) = 12 AND @Amount BETWEEN 4 AND 84))
                    THROW 51401, 'Invalid audit retention policy.', 1;
                BEGIN TRY
                    BEGIN TRANSACTION;
                    DECLARE @lock int;
                    EXEC @lock = sys.sp_getapplock @Resource = N'Identity.AuditRetention', @LockMode = 'Exclusive',
                        @LockOwner = 'Transaction', @LockTimeout = 30000, @DbPrincipal = 'public';
                    IF @lock < 0 THROW 51402, 'Could not acquire audit retention lock.', 1;
                    DECLARE @oldUnit nvarchar(6), @oldAmount int;
                    SELECT @oldUnit = Unit, @oldAmount = Amount FROM dbo.AuditRetentionPolicy WITH (UPDLOCK, HOLDLOCK) WHERE Id = 1;
                    IF @oldUnit IS NULL THROW 51403, 'Audit retention policy is missing.', 1;
                    UPDATE dbo.AuditRetentionPolicy SET Unit = @Unit, Amount = @Amount, PolicyEverChanged = 1 WHERE Id = 1;
                    DECLARE @before nvarchar(max) = (SELECT @oldUnit AS unit, @oldAmount AS amount FOR JSON PATH, WITHOUT_ARRAY_WRAPPER);
                    DECLARE @after nvarchar(max) = (SELECT @Unit AS unit, @Amount AS amount FOR JSON PATH, WITHOUT_ARRAY_WRAPPER);
                    INSERT dbo.AuditRecords (Id, ActorType, ActorId, Action, TargetType, TargetId, OccurredAt, Reason, BeforeJson, AfterJson, CorrelationId)
                        VALUES (NEWID(), N'operator', USER_NAME(), N'audit.retention_changed', N'audit_policy', N'1',
                            SYSDATETIMEOFFSET(), @Reason, @before, @after, N'audit-retention');
                    COMMIT TRANSACTION;
                END TRY
                BEGIN CATCH
                    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
                    THROW;
                END CATCH
            END
            """;

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE dbo.AuditRetentionPolicy (
                Id int NOT NULL CONSTRAINT PK_AuditRetentionPolicy PRIMARY KEY,
                Unit nvarchar(6) NOT NULL,
                Amount int NOT NULL,
                PolicyEverChanged bit NOT NULL CONSTRAINT DF_AuditRetentionPolicy_PolicyEverChanged DEFAULT 0,
                CONSTRAINT CK_AuditRetentionPolicy_Singleton CHECK (Id = 1),
                CONSTRAINT CK_AuditRetentionPolicy_Range CHECK (
                    (Unit COLLATE Latin1_General_100_BIN2 = N'days' AND DATALENGTH(Unit) = 8 AND Amount BETWEEN 90 AND 2555)
                    OR (Unit COLLATE Latin1_General_100_BIN2 = N'months' AND DATALENGTH(Unit) = 12 AND Amount BETWEEN 4 AND 84))
            );
            INSERT dbo.AuditRetentionPolicy (Id, Unit, Amount) VALUES (1, N'months', 12);
            CREATE TABLE dbo.AuditLegalHolds (
                Id uniqueidentifier NOT NULL CONSTRAINT PK_AuditLegalHolds PRIMARY KEY,
                Scope nvarchar(12) NOT NULL,
                SubjectId uniqueidentifier NULL,
                PlacedAt datetimeoffset NOT NULL,
                ReleasedAt datetimeoffset NULL,
                CONSTRAINT CK_AuditLegalHolds_Scope CHECK (
                    (Scope COLLATE Latin1_General_100_BIN2 = N'global' AND DATALENGTH(Scope) = 12 AND SubjectId IS NULL)
                    OR (Scope COLLATE Latin1_General_100_BIN2 = N'organization' AND DATALENGTH(Scope) = 24
                        AND SubjectId IS NOT NULL AND SubjectId <> CONVERT(uniqueidentifier, 0x0))
                    OR (Scope COLLATE Latin1_General_100_BIN2 = N'user' AND DATALENGTH(Scope) = 8
                        AND SubjectId IS NOT NULL AND SubjectId <> CONVERT(uniqueidentifier, 0x0))),
                CONSTRAINT CK_AuditLegalHolds_Release CHECK (ReleasedAt IS NULL OR ReleasedAt >= PlacedAt)
            );
            """);

        CreateProcedure(migrationBuilder, SetPolicyProcedure);

        CreateProcedure(migrationBuilder, """
            CREATE PROCEDURE dbo.usp_PlaceAuditLegalHold
                @Id uniqueidentifier, @Scope nvarchar(max), @SubjectId uniqueidentifier, @Reason nvarchar(max)
            AS
            BEGIN
                SET NOCOUNT ON;
                SET XACT_ABORT ON;
                IF @@TRANCOUNT <> 0 OR (2 & @@OPTIONS) = 2 THROW 51400, 'An independent transaction with implicit transactions disabled is required.', 1;
                IF @Id IS NULL OR @Id = CONVERT(uniqueidentifier, 0x0) OR @Scope IS NULL OR @Reason IS NULL
                    OR LTRIM(RTRIM(@Reason)) = N'' OR DATALENGTH(@Reason) > 2000 OR NOT (
                        (@Scope COLLATE Latin1_General_100_BIN2 = N'global' AND DATALENGTH(@Scope) = 12 AND @SubjectId IS NULL)
                        OR (@Scope COLLATE Latin1_General_100_BIN2 = N'organization' AND DATALENGTH(@Scope) = 24
                            AND @SubjectId IS NOT NULL AND @SubjectId <> CONVERT(uniqueidentifier, 0x0))
                        OR (@Scope COLLATE Latin1_General_100_BIN2 = N'user' AND DATALENGTH(@Scope) = 8
                            AND @SubjectId IS NOT NULL AND @SubjectId <> CONVERT(uniqueidentifier, 0x0)))
                    THROW 51404, 'Invalid legal hold.', 1;
                BEGIN TRY
                    BEGIN TRANSACTION;
                    DECLARE @lock int;
                    EXEC @lock = sys.sp_getapplock @Resource = N'Identity.AuditRetention', @LockMode = 'Exclusive',
                        @LockOwner = 'Transaction', @LockTimeout = 30000, @DbPrincipal = 'public';
                    IF @lock < 0 THROW 51402, 'Could not acquire audit retention lock.', 1;
                    DECLARE @now datetimeoffset = SYSDATETIMEOFFSET();
                    INSERT dbo.AuditLegalHolds (Id, Scope, SubjectId, PlacedAt) VALUES (@Id, @Scope, @SubjectId, @now);
                    DECLARE @after nvarchar(max) = (SELECT @Scope AS scope, @SubjectId AS subjectId FOR JSON PATH, WITHOUT_ARRAY_WRAPPER, INCLUDE_NULL_VALUES);
                    INSERT dbo.AuditRecords (Id, ActorType, ActorId, Action, TargetType, TargetId, OccurredAt, Reason, AfterJson, CorrelationId)
                        VALUES (NEWID(), N'operator', USER_NAME(), N'audit.hold_placed', N'audit_hold', CONVERT(nvarchar(36), @Id),
                            @now, @Reason, @after, N'audit-retention');
                    COMMIT TRANSACTION;
                END TRY
                BEGIN CATCH
                    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
                    THROW;
                END CATCH
            END
            """);

        CreateProcedure(migrationBuilder, """
            CREATE PROCEDURE dbo.usp_ReleaseAuditLegalHold @Id uniqueidentifier, @Reason nvarchar(max)
            AS
            BEGIN
                SET NOCOUNT ON;
                SET XACT_ABORT ON;
                IF @@TRANCOUNT <> 0 OR (2 & @@OPTIONS) = 2 THROW 51400, 'An independent transaction with implicit transactions disabled is required.', 1;
                IF @Id IS NULL OR @Id = CONVERT(uniqueidentifier, 0x0) OR @Reason IS NULL
                    OR LTRIM(RTRIM(@Reason)) = N'' OR DATALENGTH(@Reason) > 2000
                    THROW 51404, 'Invalid legal hold release.', 1;
                BEGIN TRY
                    BEGIN TRANSACTION;
                    DECLARE @lock int;
                    EXEC @lock = sys.sp_getapplock @Resource = N'Identity.AuditRetention', @LockMode = 'Exclusive',
                        @LockOwner = 'Transaction', @LockTimeout = 30000, @DbPrincipal = 'public';
                    IF @lock < 0 THROW 51402, 'Could not acquire audit retention lock.', 1;
                    DECLARE @now datetimeoffset = SYSDATETIMEOFFSET();
                    UPDATE dbo.AuditLegalHolds SET ReleasedAt = @now WHERE Id = @Id AND ReleasedAt IS NULL;
                    IF @@ROWCOUNT <> 1 THROW 51405, 'Legal hold is missing or already released.', 1;
                    INSERT dbo.AuditRecords (Id, ActorType, ActorId, Action, TargetType, TargetId, OccurredAt, Reason, CorrelationId)
                        VALUES (NEWID(), N'operator', USER_NAME(), N'audit.hold_released', N'audit_hold', CONVERT(nvarchar(36), @Id),
                            @now, @Reason, N'audit-retention');
                    COMMIT TRANSACTION;
                END TRY
                BEGIN CATCH
                    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
                    THROW;
                END CATCH
            END
            """);

        foreach (var role in new[]
        {
            "CoreRuntime", "WorkerRuntime", "ProviderLogRuntime", "OrganizationDeletionRuntime",
            "OrganizationDeletionRecoveryRuntime", "AccountDeletionRuntime", "AccountDeletionRecoveryRuntime"
        })
            migrationBuilder.Sql($"""
                DENY SELECT, INSERT, UPDATE, DELETE, ALTER, TAKE OWNERSHIP ON dbo.AuditRetentionPolicy TO [{role}];
                DENY SELECT, INSERT, UPDATE, DELETE, ALTER, TAKE OWNERSHIP ON dbo.AuditLegalHolds TO [{role}];
                DENY EXECUTE ON dbo.usp_SetAuditRetentionPolicy TO [{role}];
                DENY EXECUTE ON dbo.usp_PlaceAuditLegalHold TO [{role}];
                DENY EXECUTE ON dbo.usp_ReleaseAuditLegalHold TO [{role}];
                """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""
            DECLARE @lock int;
            EXEC @lock = sys.sp_getapplock @Resource = N'Identity.AuditRetention', @LockMode = 'Exclusive',
                @LockOwner = 'Transaction', @LockTimeout = 30000, @DbPrincipal = 'public';
            IF @lock < 0 THROW 51402, 'Could not acquire audit retention lock.', 1;
            IF NOT EXISTS (SELECT 1 FROM dbo.AuditRetentionPolicy WHERE Id = 1 AND Unit = N'months' AND Amount = 12 AND PolicyEverChanged = 0)
                OR EXISTS (SELECT 1 FROM dbo.AuditLegalHolds)
                OR EXISTS (SELECT 1 FROM dbo.AuditRecords WHERE Action IN
                    (N'audit.retention_changed', N'audit.hold_placed', N'audit.hold_released'))
                THROW 51406, 'Configured audit retention or hold history cannot be downgraded.', 1;
            DROP PROCEDURE dbo.usp_ReleaseAuditLegalHold;
            DROP PROCEDURE dbo.usp_PlaceAuditLegalHold;
            DROP PROCEDURE dbo.usp_SetAuditRetentionPolicy;
            DROP TABLE dbo.AuditLegalHolds;
            DROP TABLE dbo.AuditRetentionPolicy;
            """);

    private static void CreateProcedure(MigrationBuilder migrationBuilder, string sql) =>
        migrationBuilder.Sql($"EXEC(N'{sql.Replace("'", "''", StringComparison.Ordinal)}');");
}
