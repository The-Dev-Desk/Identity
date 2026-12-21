using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Identity.Infrastructure.Persistence.Database.Migrations;

/// <summary>Installs the restricted audit operation for resolving uncertain provider deletion requests.</summary>
[DbContext(typeof(IdentityDbContext))]
[Migration("20261220120000_ProviderDeletionAttemptResolution")]
public sealed class ProviderDeletionAttemptResolution : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            EXEC(N'CREATE PROCEDURE dbo.usp_AssertProviderDeletionResolutionAccess AS
            BEGIN SET NOCOUNT ON; SELECT CAST(1 AS bit); END');
            """);
        var procedure = """
            CREATE PROCEDURE dbo.usp_RecordProviderDeletionResolution
                @OperationId uniqueidentifier, @AttemptId uniqueidentifier, @Reason nvarchar(max)
            WITH EXECUTE AS OWNER
            AS
            BEGIN
                SET NOCOUNT ON;
                SET XACT_ABORT ON;
                IF @@TRANCOUNT <> 0 OR (2 & @@OPTIONS) = 2
                    THROW 51470, 'Provider request resolution requires an independent session.', 1;
                IF @OperationId IS NULL OR @OperationId = CONVERT(uniqueidentifier, 0x0)
                    OR @AttemptId IS NULL OR @AttemptId = CONVERT(uniqueidentifier, 0x0)
                    OR @Reason IS NULL OR LTRIM(RTRIM(@Reason)) = N'' OR DATALENGTH(@Reason) > 2000
                    THROW 51471, 'Invalid provider request resolution.', 1;
                IF ISNULL(APPLOCK_MODE(N'public', N'Identity.AuditRetention', N'Session'), N'') <> N'Exclusive'
                    THROW 51472, 'The deletion recovery barrier is not held by this session.', 1;
                IF NOT EXISTS (SELECT 1 FROM dbo.AccountDeletionRequests AS r
                    JOIN dbo.Users AS u ON u.Id = r.UserId
                    WHERE r.OperationId = @OperationId AND r.Completed = 0 AND u.Status = N'disabled')
                    THROW 51473, 'The pending account deletion is not proven in this database.', 1;
                INSERT dbo.AuditRecords (Id, ActorType, ActorId, Action, TargetType, TargetId, OccurredAt, Reason, AfterJson, CorrelationId)
                    VALUES (NEWID(), N'operator', ORIGINAL_LOGIN(), N'provider.deletion.resolution_attested', N'provider_deletion_attempt',
                        CONVERT(nvarchar(36), @AttemptId), SYSDATETIMEOFFSET(), @Reason,
                        (SELECT @OperationId AS operationId FOR JSON PATH, WITHOUT_ARRAY_WRAPPER), N'provider-deletion-resolution');
            END
            """;
        migrationBuilder.Sql($"EXEC(N'{procedure.Replace("'", "''", StringComparison.Ordinal)}');");
        migrationBuilder.Sql("GRANT EXECUTE ON dbo.usp_RecordProviderDeletionResolution TO DeletionRecoveryOperator;");
        migrationBuilder.Sql("GRANT EXECUTE ON dbo.usp_AssertProviderDeletionResolutionAccess TO DeletionRecoveryOperator;");
        foreach (var role in new[]
        {
            "CoreRuntime", "WorkerRuntime", "ProviderLogRuntime", "OrganizationDeletionRuntime",
            "OrganizationDeletionRecoveryRuntime", "AccountDeletionRuntime", "AccountDeletionRecoveryRuntime"
        })
        {
            migrationBuilder.Sql($"DENY EXECUTE ON dbo.usp_RecordProviderDeletionResolution TO [{role}];");
            migrationBuilder.Sql($"DENY EXECUTE ON dbo.usp_AssertProviderDeletionResolutionAccess TO [{role}];");
        }
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""
            DROP PROCEDURE dbo.usp_RecordProviderDeletionResolution;
            DROP PROCEDURE dbo.usp_AssertProviderDeletionResolutionAccess;
            """);
}
