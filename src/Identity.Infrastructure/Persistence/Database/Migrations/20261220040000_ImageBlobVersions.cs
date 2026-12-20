using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Identity.Infrastructure.Persistence.Database.Migrations;

/// <summary>Records image blob version identifiers and content hashes at finalization.</summary>
[DbContext(typeof(IdentityDbContext))]
[Migration("20261220040000_ImageBlobVersions")]
public sealed class ImageBlobVersions : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE dbo.UserImageSlots ADD CONSTRAINT CK_UserImageSlots_BlobContentSha256
                CHECK (BlobContentSha256 IS NULL OR DATALENGTH(BlobContentSha256) = 32);
            ALTER TABLE dbo.OrganizationImageSlots ADD CONSTRAINT CK_OrganizationImageSlots_BlobContentSha256
                CHECK (BlobContentSha256 IS NULL OR DATALENGTH(BlobContentSha256) = 32);
            """);
        SetCompletionProcedure(migrationBuilder, true);
        migrationBuilder.Sql("CREATE ROLE ImageRecoveryEvidenceReader AUTHORIZATION dbo;");
        var listEvidence = """
            CREATE PROCEDURE dbo.usp_ListImageRecoveryEvidence
                @AfterKind tinyint = NULL, @AfterOwnerId uniqueidentifier = NULL, @Limit int
            AS
            BEGIN
                SET NOCOUNT ON;
                IF @Limit IS NULL OR @Limit NOT BETWEEN 1 AND 100
                    OR (@AfterKind IS NULL AND @AfterOwnerId IS NOT NULL)
                    OR (@AfterKind IS NOT NULL AND (@AfterKind NOT IN (0, 1) OR @AfterOwnerId IS NULL
                        OR @AfterOwnerId = CONVERT(uniqueidentifier, 0x0)))
                    THROW 51301, 'Invalid image evidence pagination.', 1;
                SELECT TOP (@Limit) Kind, OwnerId, HasImage, Pending, BlobVersionId, BlobContentSha256 FROM (
                    SELECT CONVERT(tinyint, 0) AS Kind, UserId AS OwnerId, HasImage,
                        CONVERT(bit, CASE WHEN PendingOperationId IS NULL THEN 0 ELSE 1 END) AS Pending,
                        BlobVersionId, BlobContentSha256
                        FROM dbo.UserImageSlots
                    UNION ALL
                    SELECT CONVERT(tinyint, 1), OrganizationId, HasImage,
                        CONVERT(bit, CASE WHEN PendingOperationId IS NULL THEN 0 ELSE 1 END),
                        BlobVersionId, BlobContentSha256
                        FROM dbo.OrganizationImageSlots
                ) AS slots
                WHERE @AfterKind IS NULL OR Kind > @AfterKind OR (Kind = @AfterKind AND OwnerId > @AfterOwnerId)
                ORDER BY Kind, OwnerId;
            END
            """;
        migrationBuilder.Sql($"EXEC(N'{listEvidence.Replace("'", "''", StringComparison.Ordinal)}');");
        var slotExists = """
            CREATE PROCEDURE dbo.usp_ImageRecoverySlotExists @Kind tinyint, @OwnerId uniqueidentifier
            AS
            BEGIN
                SET NOCOUNT ON;
                IF @Kind IS NULL OR @Kind NOT IN (0, 1) OR @OwnerId IS NULL
                    OR @OwnerId = CONVERT(uniqueidentifier, 0x0)
                    THROW 51301, 'Invalid image evidence owner.', 1;
                DECLARE @Exists bit = 0;
                IF @Kind = 0 AND EXISTS (SELECT 1 FROM dbo.UserImageSlots WHERE UserId = @OwnerId) SET @Exists = 1;
                IF @Kind = 1 AND EXISTS (SELECT 1 FROM dbo.OrganizationImageSlots WHERE OrganizationId = @OwnerId) SET @Exists = 1;
                SELECT @Exists;
            END
            """;
        migrationBuilder.Sql($"EXEC(N'{slotExists.Replace("'", "''", StringComparison.Ordinal)}');");
        migrationBuilder.Sql("""
            GRANT EXECUTE ON dbo.usp_ListImageRecoveryEvidence TO ImageRecoveryEvidenceReader;
            GRANT EXECUTE ON dbo.usp_ImageRecoverySlotExists TO ImageRecoveryEvidenceReader;
            DENY SELECT, INSERT, UPDATE, DELETE, ALTER, TAKE OWNERSHIP ON dbo.UserImageSlots TO ImageRecoveryEvidenceReader;
            DENY SELECT, INSERT, UPDATE, DELETE, ALTER, TAKE OWNERSHIP ON dbo.OrganizationImageSlots TO ImageRecoveryEvidenceReader;
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            EXEC dbo.usp_LockCore;
            IF EXISTS (SELECT 1 FROM dbo.UserImageSlots WHERE BlobVersionId IS NOT NULL OR BlobContentSha256 IS NOT NULL)
                OR EXISTS (SELECT 1 FROM dbo.OrganizationImageSlots WHERE BlobVersionId IS NOT NULL OR BlobContentSha256 IS NOT NULL)
                THROW 51307, 'Image blob version evidence must be preserved before rollback.', 1;
            """);
        SetCompletionProcedure(migrationBuilder, false);
        migrationBuilder.Sql("""
            DROP PROCEDURE dbo.usp_ListImageRecoveryEvidence;
            DROP PROCEDURE dbo.usp_ImageRecoverySlotExists;
            DROP ROLE ImageRecoveryEvidenceReader;
            """);
    }

    private static void SetCompletionProcedure(MigrationBuilder migrationBuilder, bool includeVersion)
    {
        var parameter = includeVersion ? ", @BlobVersionId nvarchar(max) = NULL" : "";
        var validation = includeVersion
            ? """
              IF @BlobVersionId IS NOT NULL AND
                  (DATALENGTH(@BlobVersionId) > 512 OR LTRIM(RTRIM(@BlobVersionId)) = N'')
                  THROW 51301, 'Invalid blob version identifier.', 1;
              """
            : "";
        var assignment = includeVersion
            ? ", BlobVersionId = @BlobVersionId, BlobContentSha256 = HASHBYTES('SHA2_256', PendingContent)" : "";
        var procedure = $$"""
            ALTER PROCEDURE dbo.usp_CompleteImage
                @Kind tinyint, @OwnerId uniqueidentifier, @OperationId uniqueidentifier{{parameter}}
            AS
            BEGIN
                SET NOCOUNT ON;
                IF @@TRANCOUNT <> 0 THROW 51300, 'Image recovery requires an independent transaction.', 1;
                SET XACT_ABORT ON;
                BEGIN TRY
                    BEGIN TRANSACTION;
                    EXEC dbo.usp_LockCore;
                    IF @Kind IS NULL OR @Kind NOT IN (0, 1) OR @OwnerId IS NULL
                        OR @OwnerId = CONVERT(uniqueidentifier, 0x0) OR @OperationId IS NULL
                        OR @OperationId = CONVERT(uniqueidentifier, 0x0)
                        THROW 51301, 'Invalid image recovery parameters.', 1;
                    {{validation}}
                    IF @Kind = 0
                        UPDATE dbo.UserImageSlots SET HasImage = CASE WHEN DATALENGTH(PendingContent) > 0 THEN 1 ELSE 0 END,
                            PendingContent = NULL, PendingOperationId = NULL{{assignment}}
                            WHERE UserId = @OwnerId AND PendingOperationId = @OperationId;
                    ELSE
                        UPDATE dbo.OrganizationImageSlots SET HasImage = CASE WHEN DATALENGTH(PendingContent) > 0 THEN 1 ELSE 0 END,
                            PendingContent = NULL, PendingOperationId = NULL{{assignment}}
                            WHERE OrganizationId = @OwnerId AND PendingOperationId = @OperationId;
                    DECLARE @Updated bit = CASE WHEN @@ROWCOUNT = 1 THEN 1 ELSE 0 END;
                    COMMIT TRANSACTION;
                    SELECT @Updated AS Updated;
                END TRY
                BEGIN CATCH
                    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
                    THROW;
                END CATCH
            END
            """;
        migrationBuilder.Sql($"EXEC(N'{procedure.Replace("'", "''", StringComparison.Ordinal)}');");
    }
}
