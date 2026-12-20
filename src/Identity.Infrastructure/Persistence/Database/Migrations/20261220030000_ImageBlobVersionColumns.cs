using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Identity.Infrastructure.Persistence.Database.Migrations;

/// <summary>Adds columns for image blob version and content evidence.</summary>
[DbContext(typeof(IdentityDbContext))]
[Migration("20261220030000_ImageBlobVersionColumns")]
public sealed class ImageBlobVersionColumns : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE dbo.UserImageSlots ADD BlobVersionId nvarchar(256) NULL, BlobContentSha256 varbinary(32) NULL;
            ALTER TABLE dbo.OrganizationImageSlots ADD BlobVersionId nvarchar(256) NULL, BlobContentSha256 varbinary(32) NULL;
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
        migrationBuilder.Sql("""
            ALTER TABLE dbo.UserImageSlots DROP CONSTRAINT CK_UserImageSlots_BlobContentSha256;
            ALTER TABLE dbo.UserImageSlots DROP COLUMN BlobVersionId, BlobContentSha256;
            ALTER TABLE dbo.OrganizationImageSlots DROP CONSTRAINT CK_OrganizationImageSlots_BlobContentSha256;
            ALTER TABLE dbo.OrganizationImageSlots DROP COLUMN BlobVersionId, BlobContentSha256;
            """);
    }
}
