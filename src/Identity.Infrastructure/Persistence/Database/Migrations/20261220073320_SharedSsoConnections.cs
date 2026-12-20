using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Identity.Infrastructure.Persistence.Database.Migrations
{
    /// <inheritdoc />
    public partial class SharedSsoConnections : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                CREATE TABLE dbo.SsoConnections (
                    Id uniqueidentifier NOT NULL CONSTRAINT PK_SsoConnections PRIMARY KEY,
                    ConnectionName nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
                    ConnectionId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL,
                    Version bigint NOT NULL CONSTRAINT DF_SsoConnections_Version DEFAULT 0,
                    IssuanceOperationId uniqueidentifier NULL
                );
                INSERT dbo.SsoConnections (Id, ConnectionName, ConnectionId, Version, IssuanceOperationId)
                    SELECT OrganizationId, ConnectionName, ConnectionId, Version, IssuanceOperationId
                    FROM dbo.OrganizationSsoConnections;
                GRANT SELECT, INSERT, UPDATE ON OBJECT::dbo.SsoConnections TO ApiRuntime;
                DROP TRIGGER dbo.TR_OrganizationSsoConnections_ProtectIssuance;
                """);
            migrationBuilder.DropIndex("IX_OrganizationSsoConnections_ConnectionId", "OrganizationSsoConnections");
            migrationBuilder.DropIndex("IX_OrganizationSsoConnections_ConnectionName", "OrganizationSsoConnections");
            migrationBuilder.DropCheckConstraint("CK_OrganizationSsoConnections_ActiveId", "OrganizationSsoConnections");
            migrationBuilder.AddColumn<Guid>("SsoConnectionId", "OrganizationSsoConnections", type: "uniqueidentifier",
                nullable: false, defaultValue: Guid.Empty)
                .Annotation("Relational:DefaultConstraintName", "DF_OrganizationSsoConnections_SsoConnectionId");
            migrationBuilder.AddColumn<bool>("CanManageConnection", "OrganizationSsoConnections", type: "bit", nullable: false, defaultValue: true)
                .Annotation("Relational:DefaultConstraintName", "DF_OrganizationSsoConnections_CanManageConnection");
            migrationBuilder.Sql("""
                EXEC(N'UPDATE dbo.OrganizationSsoConnections SET SsoConnectionId = OrganizationId;');
                ALTER TABLE dbo.OrganizationSsoConnections DROP CONSTRAINT DF_OrganizationSsoConnections_SsoConnectionId;
                ALTER TABLE dbo.OrganizationSsoConnections DROP CONSTRAINT DF_OrganizationSsoConnections_CanManageConnection;
                """);
            migrationBuilder.DropColumn("ConnectionId", "OrganizationSsoConnections");
            migrationBuilder.DropColumn("ConnectionName", "OrganizationSsoConnections");
            migrationBuilder.DropColumn("IssuanceOperationId", "OrganizationSsoConnections");
            migrationBuilder.Sql("""
                EXEC(N'CREATE UNIQUE INDEX IX_OrganizationSsoConnections_Manager
                    ON dbo.OrganizationSsoConnections(SsoConnectionId) WHERE CanManageConnection = 1;');
                """);
            migrationBuilder.CreateIndex("IX_SsoConnections_ConnectionId", "SsoConnections", "ConnectionId",
                unique: true, filter: "[ConnectionId] IS NOT NULL");
            migrationBuilder.CreateIndex("IX_SsoConnections_ConnectionName", "SsoConnections", "ConnectionName", unique: true);
            migrationBuilder.Sql("""
                EXEC(N'ALTER TABLE dbo.OrganizationSsoConnections ADD CONSTRAINT
                    FK_OrganizationSsoConnections_SsoConnections_SsoConnectionId
                    FOREIGN KEY (SsoConnectionId) REFERENCES dbo.SsoConnections (Id);');
                """);
            migrationBuilder.Sql("""
                EXEC(N'CREATE TRIGGER dbo.TR_OrganizationSsoConnections_ProtectIssuance
                ON dbo.OrganizationSsoConnections AFTER DELETE AS
                BEGIN
                    SET NOCOUNT ON;
                    IF EXISTS (SELECT 1 FROM deleted d JOIN dbo.SsoConnections c ON c.Id = d.SsoConnectionId
                               WHERE c.IssuanceOperationId IS NOT NULL)
                        THROW 51211, ''Cannot delete unresolved SSO issuance fences.'', 1;
                    IF EXISTS (SELECT 1 FROM deleted d
                        JOIN dbo.OrganizationSsoConnections b ON b.SsoConnectionId = d.SsoConnectionId
                        JOIN dbo.Organizations o ON o.Id = b.OrganizationId
                        WHERE d.CanManageConnection = 1 AND b.OrganizationId <> d.OrganizationId
                            AND b.Status = N''active'' AND o.Status = N''active'')
                        THROW 51214, ''Transfer shared SSO management before deleting the managing binding.'', 1;
                END');
                EXEC(N'CREATE TRIGGER dbo.TR_OrganizationSsoConnections_ActiveId
                ON dbo.OrganizationSsoConnections AFTER INSERT, UPDATE AS
                BEGIN
                    SET NOCOUNT ON;
                    IF EXISTS (SELECT 1 FROM inserted i JOIN dbo.SsoConnections c ON c.Id = i.SsoConnectionId
                               WHERE i.Status = N''active'' AND c.ConnectionId IS NULL)
                        THROW 51212, ''Active SSO bindings require a provider connection ID.'', 1;
                END');
                EXEC(N'CREATE TRIGGER dbo.TR_SsoConnections_ActiveId
                ON dbo.SsoConnections AFTER UPDATE AS
                BEGIN
                    SET NOCOUNT ON;
                    IF EXISTS (SELECT 1 FROM inserted i JOIN dbo.OrganizationSsoConnections b ON b.SsoConnectionId = i.Id
                               WHERE i.ConnectionId IS NULL AND b.Status = N''active'')
                        THROW 51212, ''Active SSO bindings require a provider connection ID.'', 1;
                END');
                EXEC(N'CREATE TRIGGER dbo.TR_Organizations_SharedSsoManagement
                ON dbo.Organizations AFTER UPDATE AS
                BEGIN
                    SET NOCOUNT ON;
                    IF EXISTS (SELECT 1 FROM inserted i
                        JOIN deleted d ON d.Id = i.Id
                        JOIN dbo.OrganizationSsoConnections manager ON manager.OrganizationId = i.Id
                        JOIN dbo.OrganizationSsoConnections b ON b.SsoConnectionId = manager.SsoConnectionId
                        JOIN dbo.Organizations o ON o.Id = b.OrganizationId
                        WHERE d.Status = N''active'' AND i.Status <> N''active'' AND manager.CanManageConnection = 1
                            AND b.OrganizationId <> i.Id AND b.Status = N''active'' AND o.Status = N''active'')
                        THROW 51214, ''Transfer shared SSO management before archiving the managing organization.'', 1;
                END');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                IF EXISTS (SELECT SsoConnectionId FROM dbo.OrganizationSsoConnections GROUP BY SsoConnectionId HAVING COUNT(*) > 1)
                    OR EXISTS (SELECT 1 FROM dbo.SsoConnections c WHERE NOT EXISTS
                        (SELECT 1 FROM dbo.OrganizationSsoConnections b WHERE b.SsoConnectionId = c.Id))
                    THROW 51213, 'Cannot roll back shared or unbound SSO connections.', 1;
                DROP TRIGGER dbo.TR_OrganizationSsoConnections_ProtectIssuance;
                DROP TRIGGER dbo.TR_OrganizationSsoConnections_ActiveId;
                DROP TRIGGER dbo.TR_SsoConnections_ActiveId;
                DROP TRIGGER dbo.TR_Organizations_SharedSsoManagement;
                """);
            migrationBuilder.DropForeignKey("FK_OrganizationSsoConnections_SsoConnections_SsoConnectionId", "OrganizationSsoConnections");
            migrationBuilder.DropIndex("IX_OrganizationSsoConnections_Manager", "OrganizationSsoConnections");
            migrationBuilder.AddColumn<string>("ConnectionId", "OrganizationSsoConnections", type: "nvarchar(128)", maxLength: 128,
                nullable: true, collation: "Latin1_General_100_BIN2");
            migrationBuilder.AddColumn<string>("ConnectionName", "OrganizationSsoConnections", type: "nvarchar(128)", maxLength: 128,
                nullable: false, defaultValue: "", collation: "Latin1_General_100_BIN2")
                .Annotation("Relational:DefaultConstraintName", "DF_OrganizationSsoConnections_ConnectionName");
            migrationBuilder.AddColumn<Guid>("IssuanceOperationId", "OrganizationSsoConnections", type: "uniqueidentifier", nullable: true);
            migrationBuilder.Sql("""
                EXEC(N'UPDATE b SET ConnectionName = c.ConnectionName, ConnectionId = c.ConnectionId,
                    IssuanceOperationId = c.IssuanceOperationId
                FROM dbo.OrganizationSsoConnections b JOIN dbo.SsoConnections c ON c.Id = b.SsoConnectionId;');
                ALTER TABLE dbo.OrganizationSsoConnections DROP CONSTRAINT DF_OrganizationSsoConnections_ConnectionName;
                """);
            migrationBuilder.DropColumn("SsoConnectionId", "OrganizationSsoConnections");
            migrationBuilder.DropColumn("CanManageConnection", "OrganizationSsoConnections");
            migrationBuilder.DropTable("SsoConnections");
            migrationBuilder.CreateIndex("IX_OrganizationSsoConnections_ConnectionId", "OrganizationSsoConnections", "ConnectionId",
                unique: true, filter: "[ConnectionId] IS NOT NULL");
            migrationBuilder.CreateIndex("IX_OrganizationSsoConnections_ConnectionName", "OrganizationSsoConnections", "ConnectionName", unique: true);
            migrationBuilder.AddCheckConstraint("CK_OrganizationSsoConnections_ActiveId", "OrganizationSsoConnections",
                "[Status] <> N'active' OR [ConnectionId] IS NOT NULL");
            migrationBuilder.Sql("""
                EXEC(N'CREATE TRIGGER dbo.TR_OrganizationSsoConnections_ProtectIssuance
                ON dbo.OrganizationSsoConnections AFTER DELETE AS
                BEGIN
                    SET NOCOUNT ON;
                    IF EXISTS (SELECT 1 FROM deleted WHERE IssuanceOperationId IS NOT NULL)
                        THROW 51211, ''Cannot delete unresolved SSO issuance fences.'', 1;
                END');
                """);
        }
    }
}
