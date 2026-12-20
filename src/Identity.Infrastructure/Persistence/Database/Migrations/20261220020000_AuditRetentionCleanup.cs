using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Identity.Infrastructure.Persistence.Database.Migrations;

/// <summary>Installs an explicitly authorized, hold-aware audit cleanup operation.</summary>
[DbContext(typeof(IdentityDbContext))]
[Migration("20261220020000_AuditRetentionCleanup")]
public sealed class AuditRetentionCleanup : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            IF COL_LENGTH(N'dbo.AuditRetentionPolicy', N'PolicyEverChanged') IS NULL
                ALTER TABLE dbo.AuditRetentionPolicy ADD PolicyEverChanged bit NOT NULL
                    CONSTRAINT DF_AuditRetentionPolicy_PolicyEverChanged DEFAULT 1;
            """);
        migrationBuilder.Sql($"EXEC(N'{AuditRetentionPolicy.SetPolicyProcedure.Replace("'", "''", StringComparison.Ordinal)}');");
        migrationBuilder.Sql("CREATE ROLE AuditCleanupOperator AUTHORIZATION dbo;");
        var eligibility = """
            CREATE FUNCTION dbo.ufn_IsAuditRetentionExpired
                (@OccurredAt datetimeoffset, @Unit nvarchar(6), @Amount int, @Now datetimeoffset)
            RETURNS bit
            AS
            BEGIN
                IF @OccurredAt IS NULL OR @Now IS NULL OR @Unit IS NULL OR @Amount IS NULL
                    OR NOT ((@Unit COLLATE Latin1_General_100_BIN2 = N'days' AND DATALENGTH(@Unit) = 8 AND @Amount BETWEEN 90 AND 2555)
                        OR (@Unit COLLATE Latin1_General_100_BIN2 = N'months' AND DATALENGTH(@Unit) = 12 AND @Amount BETWEEN 4 AND 84))
                    RETURN 0;
                DECLARE @utc datetimeoffset = SWITCHOFFSET(@OccurredAt, '+00:00');
                RETURN CASE WHEN CASE WHEN @Unit = N'days' THEN DATEADD(day, @Amount, @utc)
                    ELSE DATEADD(month, @Amount, @utc) END <= @Now THEN 1 ELSE 0 END;
            END
            """;
        migrationBuilder.Sql($"EXEC(N'{eligibility.Replace("'", "''", StringComparison.Ordinal)}');");
        var triggerDefinition = DatabaseOperationsSql.AuditTriggerDefinition.Replace("'", "''", StringComparison.Ordinal);
        var procedure = $$"""
            CREATE PROCEDURE dbo.usp_CleanupAudit @MaximumCount int, @Reason nvarchar(max)
            WITH EXECUTE AS OWNER
            AS
            BEGIN
                SET NOCOUNT ON;
                SET XACT_ABORT ON;
                IF @@TRANCOUNT <> 0 OR (2 & @@OPTIONS) = 2
                    THROW 51410, 'Audit cleanup requires an independent transaction with implicit transactions disabled.', 1;
                IF @MaximumCount IS NULL OR @MaximumCount NOT BETWEEN 1 AND 500
                    OR @Reason IS NULL OR LTRIM(RTRIM(@Reason)) = N'' OR DATALENGTH(@Reason) > 2000
                    THROW 51411, 'Invalid audit cleanup request.', 1;
                IF EXISTS (SELECT 1 FROM sys.dm_exec_sessions WHERE session_id = @@SPID AND transaction_isolation_level = 5)
                    THROW 51412, 'Snapshot isolation is not supported for audit cleanup.', 1;
                BEGIN TRY
                    BEGIN TRANSACTION;
                    DECLARE @lock int;
                    EXEC @lock = sys.sp_getapplock @Resource = N'Identity.AuditRetention', @LockMode = 'Exclusive',
                        @LockOwner = 'Transaction', @LockTimeout = 30000, @DbPrincipal = 'public';
                    IF @lock < 0 THROW 51402, 'Could not acquire audit retention lock.', 1;

                    DECLARE @unit nvarchar(6), @amount int;
                    SELECT @unit = Unit, @amount = Amount FROM dbo.AuditRetentionPolicy WITH (UPDLOCK, HOLDLOCK) WHERE Id = 1;
                    IF @unit IS NULL OR @amount IS NULL OR NOT (
                        (@unit COLLATE Latin1_General_100_BIN2 = N'days' AND DATALENGTH(@unit) = 8 AND @amount BETWEEN 90 AND 2555)
                        OR (@unit COLLATE Latin1_General_100_BIN2 = N'months' AND DATALENGTH(@unit) = 12 AND @amount BETWEEN 4 AND 84))
                        THROW 51403, 'Audit retention policy is missing or invalid.', 1;
                    IF NOT EXISTS (SELECT 1 FROM sys.triggers AS t
                        WHERE t.object_id = OBJECT_ID(N'dbo.TR_AuditRecords_AppendOnly')
                            AND t.parent_id = OBJECT_ID(N'dbo.AuditRecords') AND t.is_disabled = 0 AND t.is_instead_of_trigger = 1
                            AND EXISTS (SELECT 1 FROM sys.trigger_events WHERE object_id = t.object_id AND type_desc = N'UPDATE')
                            AND EXISTS (SELECT 1 FROM sys.trigger_events WHERE object_id = t.object_id AND type_desc = N'DELETE'))
                        OR OBJECT_DEFINITION(OBJECT_ID(N'dbo.TR_AuditRecords_AppendOnly')) COLLATE Latin1_General_100_BIN2 <> N'{{triggerDefinition}}'
                        OR OBJECT_DEFINITION(OBJECT_ID(N'dbo.TR_AuditRecords_AppendOnly')) IS NULL
                        OR DATALENGTH(OBJECT_DEFINITION(OBJECT_ID(N'dbo.TR_AuditRecords_AppendOnly'))) <> DATALENGTH(N'{{triggerDefinition}}')
                        THROW 51413, 'Audit append-only protection is unavailable or modified.', 1;

                    DECLARE @blocked bit = CASE WHEN EXISTS (SELECT 1 FROM dbo.AuditLegalHolds WITH (HOLDLOCK) WHERE ReleasedAt IS NULL) THEN 1 ELSE 0 END;
                    DECLARE @now datetimeoffset = TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00'), @deleted int = 0;
                    IF @blocked = 0
                    BEGIN
                        SELECT TOP (@MaximumCount) Id INTO #AuditCleanupCandidates
                        FROM dbo.AuditRecords WITH (READCOMMITTEDLOCK)
                        WHERE dbo.ufn_IsAuditRetentionExpired(OccurredAt, @unit, @amount, @now) = 1
                        ORDER BY OccurredAt, Id;
                        IF EXISTS (SELECT 1 FROM #AuditCleanupCandidates)
                        BEGIN
                            DISABLE TRIGGER dbo.TR_AuditRecords_AppendOnly ON dbo.AuditRecords;
                            DELETE audit FROM dbo.AuditRecords AS audit
                                JOIN #AuditCleanupCandidates AS selected ON selected.Id = audit.Id
                                WHERE dbo.ufn_IsAuditRetentionExpired(audit.OccurredAt, @unit, @amount, @now) = 1;
                            SET @deleted = @@ROWCOUNT;
                            ENABLE TRIGGER dbo.TR_AuditRecords_AppendOnly ON dbo.AuditRecords;
                        END
                    END
                    DECLARE @after nvarchar(max) = (SELECT @unit AS unit, @amount AS amount, @deleted AS deleted,
                        @blocked AS blockedByHold FOR JSON PATH, WITHOUT_ARRAY_WRAPPER);
                    INSERT dbo.AuditRecords (Id, ActorType, ActorId, Action, TargetType, TargetId, OccurredAt, Reason, AfterJson, CorrelationId)
                        VALUES (NEWID(), N'operator', ORIGINAL_LOGIN(), N'audit.cleanup', N'audit_policy', N'1',
                            @now, @Reason, @after, N'audit-retention');
                    COMMIT TRANSACTION;
                    SELECT @deleted AS DeletedCount, @blocked AS BlockedByHold;
                END TRY
                BEGIN CATCH
                    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
                    THROW;
                END CATCH
            END
            """;
        migrationBuilder.Sql($"EXEC(N'{procedure.Replace("'", "''", StringComparison.Ordinal)}');");
        migrationBuilder.Sql("GRANT EXECUTE ON dbo.usp_CleanupAudit TO AuditCleanupOperator;");
        foreach (var role in new[]
        {
            "CoreRuntime", "WorkerRuntime", "ProviderLogRuntime", "OrganizationDeletionRuntime",
            "OrganizationDeletionRecoveryRuntime", "AccountDeletionRuntime", "AccountDeletionRecoveryRuntime"
        })
            migrationBuilder.Sql($"DENY EXECUTE ON dbo.usp_CleanupAudit TO [{role}];");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""
            DECLARE @lock int;
            EXEC @lock = sys.sp_getapplock @Resource = N'Identity.AuditRetention', @LockMode = 'Exclusive',
                @LockOwner = 'Transaction', @LockTimeout = 30000, @DbPrincipal = 'public';
            IF @lock < 0 THROW 51402, 'Could not acquire audit retention lock.', 1;
            IF NOT EXISTS (SELECT 1 FROM dbo.AuditRetentionPolicy WHERE Id = 1 AND PolicyEverChanged = 0)
                THROW 51406, 'Configured audit retention history cannot be downgraded.', 1;
            DROP PROCEDURE dbo.usp_CleanupAudit;
            DROP FUNCTION dbo.ufn_IsAuditRetentionExpired;
            DROP ROLE AuditCleanupOperator;
            """);
}
