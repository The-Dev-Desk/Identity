using Identity.Infrastructure.Persistence.Database;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Identity.Infrastructure.Persistence.Database.Migrations;

/// <summary>Prevents the account deletion runtime from bypassing checked finalization.</summary>
[DbContext(typeof(IdentityDbContext))]
[Migration("20261220060000_RestrictUncheckedAccountDeletion")]
public sealed class RestrictUncheckedAccountDeletion : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""
            DENY EXECUTE ON dbo.usp_CompleteAccountDeletion TO AccountDeletionRuntime;
            """);

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""
            REVOKE EXECUTE ON dbo.usp_CompleteAccountDeletion FROM AccountDeletionRuntime;
            GRANT EXECUTE ON dbo.usp_CompleteAccountDeletion TO AccountDeletionRuntime;
            """);
}
