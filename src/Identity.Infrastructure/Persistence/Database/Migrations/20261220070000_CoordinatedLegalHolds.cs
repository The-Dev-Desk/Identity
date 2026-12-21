using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Identity.Infrastructure.Persistence.Database.Migrations;

/// <summary>Restricts legal-hold mutation to procedures that participate in the external evidence barrier.</summary>
[DbContext(typeof(IdentityDbContext))]
[Migration("20261220070000_CoordinatedLegalHolds")]
public sealed class CoordinatedLegalHolds : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("CREATE ROLE AuditHoldOperator AUTHORIZATION dbo;");
        migrationBuilder.Sql("""
            CREATE PROCEDURE dbo.usp_AcquireAuditHoldBarrier
            AS
            BEGIN
                SET NOCOUNT ON;
                IF @@TRANCOUNT <> 0 OR (2 & @@OPTIONS) = 2
                    THROW 51430, 'The audit hold barrier requires an independent session.', 1;
                DECLARE @lock int;
                EXEC @lock = sys.sp_getapplock @Resource = N'Identity.AuditRetention', @LockMode = 'Exclusive',
                    @LockOwner = 'Session', @LockTimeout = 30000, @DbPrincipal = 'public';
                IF @lock < 0 THROW 51431, 'Could not acquire the audit hold barrier.', 1;
                SELECT CONVERT(bit, 1);
            END
            """);
        migrationBuilder.Sql("""
            CREATE PROCEDURE dbo.usp_PlaceAuditLegalHoldCoordinated
                @Id uniqueidentifier, @Scope nvarchar(max), @SubjectId uniqueidentifier,
                @ExpectedReleased bit, @Reason nvarchar(max)
            AS
            BEGIN
                SET NOCOUNT ON;
                SET XACT_ABORT ON;
                IF @@TRANCOUNT <> 0 OR (2 & @@OPTIONS) = 2
                    THROW 51400, 'An independent transaction with implicit transactions disabled is required.', 1;
                IF ISNULL(APPLOCK_MODE(N'public', N'Identity.AuditRetention', N'Session'), N'') <> N'Exclusive'
                    THROW 51432, 'The audit hold barrier is not held by this session.', 1;
                IF @Id IS NULL OR @Id = CONVERT(uniqueidentifier, 0x0) OR @Scope IS NULL OR @ExpectedReleased IS NULL OR @Reason IS NULL
                    OR LTRIM(RTRIM(@Reason)) = N'' OR DATALENGTH(@Reason) > 2000 OR NOT (
                        (@Scope COLLATE Latin1_General_100_BIN2 = N'global' AND DATALENGTH(@Scope) = 12 AND @SubjectId IS NULL)
                        OR (@Scope COLLATE Latin1_General_100_BIN2 = N'organization' AND DATALENGTH(@Scope) = 24
                            AND @SubjectId IS NOT NULL AND @SubjectId <> CONVERT(uniqueidentifier, 0x0))
                        OR (@Scope COLLATE Latin1_General_100_BIN2 = N'user' AND DATALENGTH(@Scope) = 8
                            AND @SubjectId IS NOT NULL AND @SubjectId <> CONVERT(uniqueidentifier, 0x0)))
                    THROW 51404, 'Invalid legal hold.', 1;
                BEGIN TRY
                    BEGIN TRANSACTION;
                    DECLARE @existingScope nvarchar(12), @existingSubjectId uniqueidentifier, @releasedAt datetimeoffset;
                    SELECT @existingScope = Scope, @existingSubjectId = SubjectId, @releasedAt = ReleasedAt
                        FROM dbo.AuditLegalHolds WITH (UPDLOCK, HOLDLOCK) WHERE Id = @Id;
                    IF @existingScope IS NOT NULL
                    BEGIN
                        IF @existingScope COLLATE Latin1_General_100_BIN2 <> @Scope COLLATE Latin1_General_100_BIN2
                            OR (@existingSubjectId IS NULL AND @SubjectId IS NOT NULL)
                            OR (@existingSubjectId IS NOT NULL AND @SubjectId IS NULL)
                            OR (@existingSubjectId IS NOT NULL AND @existingSubjectId <> @SubjectId)
                            OR (@releasedAt IS NOT NULL AND @ExpectedReleased = 0)
                            THROW 51433, 'The existing legal hold conflicts with the requested placement.', 1;
                    END
                    ELSE
                    BEGIN
                        DECLARE @now datetimeoffset = SYSDATETIMEOFFSET();
                        INSERT dbo.AuditLegalHolds (Id, Scope, SubjectId, PlacedAt) VALUES (@Id, @Scope, @SubjectId, @now);
                        DECLARE @after nvarchar(max) = (SELECT @Scope AS scope, @SubjectId AS subjectId
                            FOR JSON PATH, WITHOUT_ARRAY_WRAPPER, INCLUDE_NULL_VALUES);
                        INSERT dbo.AuditRecords (Id, ActorType, ActorId, Action, TargetType, TargetId, OccurredAt, Reason, AfterJson, CorrelationId)
                            VALUES (NEWID(), N'operator', USER_NAME(), N'audit.hold_placed', N'audit_hold', CONVERT(nvarchar(36), @Id),
                                @now, @Reason, @after, N'audit-retention');
                    END
                    COMMIT TRANSACTION;
                END TRY
                BEGIN CATCH
                    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
                    THROW;
                END CATCH
            END
            """);
        migrationBuilder.Sql("""
            CREATE PROCEDURE dbo.usp_ReleaseAuditLegalHoldCoordinated
                @Id uniqueidentifier, @Scope nvarchar(max), @SubjectId uniqueidentifier, @Reason nvarchar(max)
            AS
            BEGIN
                SET NOCOUNT ON;
                SET XACT_ABORT ON;
                IF @@TRANCOUNT <> 0 OR (2 & @@OPTIONS) = 2
                    THROW 51400, 'An independent transaction with implicit transactions disabled is required.', 1;
                IF ISNULL(APPLOCK_MODE(N'public', N'Identity.AuditRetention', N'Session'), N'') <> N'Exclusive'
                    THROW 51432, 'The audit hold barrier is not held by this session.', 1;
                IF @Id IS NULL OR @Id = CONVERT(uniqueidentifier, 0x0) OR @Scope IS NULL OR @Reason IS NULL
                    OR LTRIM(RTRIM(@Reason)) = N'' OR DATALENGTH(@Reason) > 2000
                    OR NOT (
                        (@Scope COLLATE Latin1_General_100_BIN2 = N'global' AND DATALENGTH(@Scope) = 12 AND @SubjectId IS NULL)
                        OR (@Scope COLLATE Latin1_General_100_BIN2 = N'organization' AND DATALENGTH(@Scope) = 24
                            AND @SubjectId IS NOT NULL AND @SubjectId <> CONVERT(uniqueidentifier, 0x0))
                        OR (@Scope COLLATE Latin1_General_100_BIN2 = N'user' AND DATALENGTH(@Scope) = 8
                            AND @SubjectId IS NOT NULL AND @SubjectId <> CONVERT(uniqueidentifier, 0x0)))
                    THROW 51404, 'Invalid legal hold release.', 1;
                BEGIN TRY
                    BEGIN TRANSACTION;
                    DECLARE @storedScope nvarchar(12), @storedSubjectId uniqueidentifier, @releasedAt datetimeoffset;
                    SELECT @storedScope = Scope, @storedSubjectId = SubjectId, @releasedAt = ReleasedAt
                        FROM dbo.AuditLegalHolds WITH (UPDLOCK, HOLDLOCK) WHERE Id = @Id;
                    IF @@ROWCOUNT <> 1
                        THROW 51405, 'Legal hold is missing.', 1;
                    IF @storedScope COLLATE Latin1_General_100_BIN2 <> @Scope COLLATE Latin1_General_100_BIN2
                        OR (@storedSubjectId IS NULL AND @SubjectId IS NOT NULL)
                        OR (@storedSubjectId IS NOT NULL AND @SubjectId IS NULL)
                        OR (@storedSubjectId IS NOT NULL AND @storedSubjectId <> @SubjectId)
                        THROW 51433, 'The legal hold conflicts with external evidence.', 1;
                    IF @releasedAt IS NULL
                    BEGIN
                        DECLARE @now datetimeoffset = SYSDATETIMEOFFSET();
                        UPDATE dbo.AuditLegalHolds SET ReleasedAt = @now WHERE Id = @Id;
                        INSERT dbo.AuditRecords (Id, ActorType, ActorId, Action, TargetType, TargetId, OccurredAt, Reason, CorrelationId)
                            VALUES (NEWID(), N'operator', USER_NAME(), N'audit.hold_released', N'audit_hold', CONVERT(nvarchar(36), @Id),
                                @now, @Reason, N'audit-retention');
                    END
                    COMMIT TRANSACTION;
                END TRY
                BEGIN CATCH
                    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
                    THROW;
                END CATCH
            END
            """);
        migrationBuilder.Sql("""
            GRANT EXECUTE ON dbo.usp_AcquireAuditHoldBarrier TO AuditHoldOperator;
            GRANT EXECUTE ON dbo.usp_PlaceAuditLegalHoldCoordinated TO AuditHoldOperator;
            GRANT EXECUTE ON dbo.usp_ReleaseAuditLegalHoldCoordinated TO AuditHoldOperator;
            DENY EXECUTE ON dbo.usp_PlaceAuditLegalHold TO AuditHoldOperator;
            DENY EXECUTE ON dbo.usp_ReleaseAuditLegalHold TO AuditHoldOperator;
            DENY SELECT, INSERT, UPDATE, DELETE, ALTER, TAKE OWNERSHIP ON dbo.AuditLegalHolds TO AuditHoldOperator;
            """);
        foreach (var role in new[]
        {
            "CoreRuntime", "WorkerRuntime", "ProviderLogRuntime", "OrganizationDeletionRuntime",
            "OrganizationDeletionRecoveryRuntime", "AccountDeletionRuntime", "AccountDeletionRecoveryRuntime"
        })
            migrationBuilder.Sql($"""
                DENY EXECUTE ON dbo.usp_AcquireAuditHoldBarrier TO [{role}];
                DENY EXECUTE ON dbo.usp_PlaceAuditLegalHoldCoordinated TO [{role}];
                DENY EXECUTE ON dbo.usp_ReleaseAuditLegalHoldCoordinated TO [{role}];
                """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""
            DECLARE @lock int;
            EXEC @lock = sys.sp_getapplock @Resource = N'Identity.AuditRetention', @LockMode = 'Exclusive',
                @LockOwner = 'Transaction', @LockTimeout = 30000, @DbPrincipal = 'public';
            IF @lock < 0 THROW 51402, 'Could not acquire audit retention lock.', 1;
            IF EXISTS (SELECT 1 FROM dbo.AuditLegalHolds)
                THROW 51434, 'Legal-hold history prevents removal of coordinated hold controls.', 1;
            DROP PROCEDURE dbo.usp_ReleaseAuditLegalHoldCoordinated;
            DROP PROCEDURE dbo.usp_PlaceAuditLegalHoldCoordinated;
            DROP PROCEDURE dbo.usp_AcquireAuditHoldBarrier;
            DROP ROLE AuditHoldOperator;
            """);
}
