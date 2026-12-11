using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AeroGuard.DataAccess.Data.Migrations
{
    /// <inheritdoc />
    public partial class AccountAuditOutbox : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PendingEmail",
                table: "AspNetUsers",
                type: "nvarchar(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "PendingEmailRequestedAtUtc",
                table: "AspNetUsers",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PendingNormalizedEmail",
                table: "AspNetUsers",
                type: "nvarchar(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ActorKind",
                table: "AccountSecurityEvents",
                type: "nvarchar(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ApprovalRef",
                table: "AccountSecurityEvents",
                type: "nvarchar(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "InitiatedByUserId",
                table: "AccountSecurityEvents",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MaintainerRef",
                table: "AccountSecurityEvents",
                type: "nvarchar(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProcessName",
                table: "AccountSecurityEvents",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "AuditFieldChanges",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    AccountSecurityEventId = table.Column<long>(type: "bigint", nullable: false),
                    FieldName = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    OldValue = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    NewValue = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    ValuePolicy = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    OldValueSha256 = table.Column<byte[]>(type: "binary(32)", fixedLength: true, maxLength: 32, nullable: true),
                    NewValueSha256 = table.Column<byte[]>(type: "binary(32)", fixedLength: true, maxLength: 32, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AuditFieldChanges", x => x.Id);
                    table.CheckConstraint("CK_AuditFieldChanges_ValuePolicy", "[ValuePolicy] IN ('SAFE','MASKED','LONG_TEXT')");
                    table.ForeignKey(
                        name: "FK_AuditFieldChanges_AccountSecurityEvents_AccountSecurityEventId",
                        column: x => x.AccountSecurityEventId,
                        principalTable: "AccountSecurityEvents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "EmailOutboxEntries",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    UserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Kind = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    Status = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Attempts = table.Column<int>(type: "int", nullable: false),
                    QueuedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    LastAttemptAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    CompletedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    OutcomeCode = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EmailOutboxEntries", x => x.Id);
                    table.CheckConstraint("CK_EmailOutboxEntries_Attempts", "[Attempts] >= 0");
                    table.CheckConstraint("CK_EmailOutboxEntries_Kind", "[Kind] IN ('PASSWORD_RESET','PASSWORD_CHANGED','EMAIL_VERIFICATION','EMAIL_CHANGE_VERIFICATION','EMAIL_CHANGE_NOTICE')");
                    table.CheckConstraint("CK_EmailOutboxEntries_Status", "[Status] IN ('QUEUED','SENT','FAILED','DISABLED','NOT_ALLOWED','DROPPED')");
                    table.ForeignKey(
                        name: "FK_EmailOutboxEntries_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AspNetUsers_PendingNormalizedEmail",
                table: "AspNetUsers",
                column: "PendingNormalizedEmail",
                unique: true,
                filter: "[PendingNormalizedEmail] IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_AccountSecurityEvents_ActorKind",
                table: "AccountSecurityEvents",
                sql: "[ActorKind] IS NULL OR [ActorKind] IN ('USER','SYSTEM','MAINTAINER','ANONYMOUS')");

            migrationBuilder.CreateIndex(
                name: "IX_AuditFieldChanges_AccountSecurityEventId",
                table: "AuditFieldChanges",
                column: "AccountSecurityEventId");

            migrationBuilder.CreateIndex(
                name: "IX_EmailOutboxEntries_Status",
                table: "EmailOutboxEntries",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "IX_EmailOutboxEntries_UserId_QueuedAtUtc",
                table: "EmailOutboxEntries",
                columns: new[] { "UserId", "QueuedAtUtc" });

            // Triggers go through EXEC so the idempotent script (IF NOT EXISTS ... BEGIN ... END) stays valid:
            // CREATE TRIGGER must be the first statement of its batch (Msg 156 in the M12-M15 script).
            migrationBuilder.Sql(@"EXEC(N'
CREATE TRIGGER dbo.TR_AuditFieldChanges_AppendOnly ON dbo.AuditFieldChanges INSTEAD OF UPDATE, DELETE AS
BEGIN
    THROW 51063, ''Audit field changes are append-only.'', 1;
END')");
            // The ledger is updated by the dispatch worker (status), but never deleted.
            migrationBuilder.Sql(@"EXEC(N'
CREATE TRIGGER dbo.TR_EmailOutboxEntries_NoDelete ON dbo.EmailOutboxEntries INSTEAD OF DELETE AS
BEGIN
    THROW 51064, ''The e-mail ledger is never deleted.'', 1;
END')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Rolling back would drop audit evidence (field changes, attribution, mail ledger) or a pending address.
            migrationBuilder.Sql(@"EXEC(N'
IF EXISTS (SELECT 1 FROM dbo.AuditFieldChanges) OR EXISTS (SELECT 1 FROM dbo.EmailOutboxEntries)
   OR EXISTS (SELECT 1 FROM dbo.AccountSecurityEvents WHERE ActorKind IS NOT NULL)
   OR EXISTS (SELECT 1 FROM dbo.AspNetUsers WHERE PendingEmail IS NOT NULL)
    THROW 51065, ''Migration 16 holds account audit evidence; restore the pre-migration backup instead of rolling back.'', 1;')");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS dbo.TR_EmailOutboxEntries_NoDelete;");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS dbo.TR_AuditFieldChanges_AppendOnly;");

            migrationBuilder.DropTable(
                name: "AuditFieldChanges");

            migrationBuilder.DropTable(
                name: "EmailOutboxEntries");

            migrationBuilder.DropIndex(
                name: "IX_AspNetUsers_PendingNormalizedEmail",
                table: "AspNetUsers");

            migrationBuilder.DropCheckConstraint(
                name: "CK_AccountSecurityEvents_ActorKind",
                table: "AccountSecurityEvents");

            migrationBuilder.DropColumn(
                name: "PendingEmail",
                table: "AspNetUsers");

            migrationBuilder.DropColumn(
                name: "PendingEmailRequestedAtUtc",
                table: "AspNetUsers");

            migrationBuilder.DropColumn(
                name: "PendingNormalizedEmail",
                table: "AspNetUsers");

            migrationBuilder.DropColumn(
                name: "ActorKind",
                table: "AccountSecurityEvents");

            migrationBuilder.DropColumn(
                name: "ApprovalRef",
                table: "AccountSecurityEvents");

            migrationBuilder.DropColumn(
                name: "InitiatedByUserId",
                table: "AccountSecurityEvents");

            migrationBuilder.DropColumn(
                name: "MaintainerRef",
                table: "AccountSecurityEvents");

            migrationBuilder.DropColumn(
                name: "ProcessName",
                table: "AccountSecurityEvents");
        }
    }
}
