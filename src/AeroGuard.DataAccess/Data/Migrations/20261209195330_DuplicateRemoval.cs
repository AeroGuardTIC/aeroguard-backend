using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AeroGuard.DataAccess.Data.Migrations
{
    /// <inheritdoc />
    public partial class DuplicateRemoval : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "FileDeletedAtUtc",
                table: "MediaAssets",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RemovalReason",
                table: "MediaAssets",
                type: "nvarchar(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "RemovedAtUtc",
                table: "MediaAssets",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "RemovedByUserId",
                table: "MediaAssets",
                type: "uniqueidentifier",
                nullable: true);

            // Hand-added (R9 / DEC-B1): the existing ImmutableOriginal and NoDelete triggers are unchanged. This new trigger makes
            // a removal final: once set, the removal fields never change, and the file-deletion time is set at most once.
            migrationBuilder.Sql(@"
CREATE TRIGGER dbo.TR_MediaAssets_RemovalFinal ON dbo.MediaAssets AFTER UPDATE AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS (SELECT 1 FROM inserted i JOIN deleted d ON i.Id = d.Id
               WHERE (d.RemovedAtUtc IS NOT NULL AND (i.RemovedAtUtc IS NULL OR i.RemovedAtUtc <> d.RemovedAtUtc
                          OR ISNULL(i.RemovedByUserId, '00000000-0000-0000-0000-000000000000') <> ISNULL(d.RemovedByUserId, '00000000-0000-0000-0000-000000000000')
                          OR ISNULL(i.RemovalReason, N'') <> ISNULL(d.RemovalReason, N'')))
                  OR (d.FileDeletedAtUtc IS NOT NULL AND (i.FileDeletedAtUtc IS NULL OR i.FileDeletedAtUtc <> d.FileDeletedAtUtc))
                  OR (i.RemovedAtUtc IS NULL AND (i.RemovedByUserId IS NOT NULL OR i.RemovalReason IS NOT NULL OR i.FileDeletedAtUtc IS NOT NULL))
                  OR (i.RemovedAtUtc IS NOT NULL AND (i.RemovedByUserId IS NULL OR i.RemovalReason IS NULL)))
        THROW 51008, 'A media removal is final and cannot be changed.', 1;
END");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Rolling back would drop the removal record and make removed uploads (whose files are gone) visible again.
            // Refused once any removal exists: restore the pre-#14 database AND media backups instead (R9 rollback procedure).
            migrationBuilder.Sql(@"IF EXISTS (SELECT 1 FROM dbo.MediaAssets WHERE RemovedAtUtc IS NOT NULL)
    THROW 51009, 'Rollback of migration #14 refused: removed duplicates exist. Restore the database and media backups instead.', 1;");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS dbo.TR_MediaAssets_RemovalFinal;");

            migrationBuilder.DropColumn(
                name: "FileDeletedAtUtc",
                table: "MediaAssets");

            migrationBuilder.DropColumn(
                name: "RemovalReason",
                table: "MediaAssets");

            migrationBuilder.DropColumn(
                name: "RemovedAtUtc",
                table: "MediaAssets");

            migrationBuilder.DropColumn(
                name: "RemovedByUserId",
                table: "MediaAssets");
        }
    }
}
