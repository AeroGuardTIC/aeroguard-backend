using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AeroGuard.DataAccess.Data.Migrations
{
    /// <inheritdoc />
    public partial class MediaIntake : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "MediaAssets",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    FlightId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Kind = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    ContentType = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    OriginalFileName = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: false),
                    SizeBytes = table.Column<long>(type: "bigint", nullable: false),
                    Sha256 = table.Column<byte[]>(type: "binary(32)", fixedLength: true, maxLength: 32, nullable: false),
                    StorageKey = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    UploadedByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    UploadedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    EvidenceSource = table.Column<string>(type: "nvarchar(30)", maxLength: 30, nullable: false),
                    CapturedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ProcessingState = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    FrameIntervalMs = table.Column<int>(type: "int", nullable: true),
                    ProcessingError = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: true),
                    ProcessingUpdatedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ProcessingAttempts = table.Column<int>(type: "int", nullable: false),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MediaAssets", x => x.Id);
                    table.ForeignKey(
                        name: "FK_MediaAssets_AspNetUsers_UploadedByUserId",
                        column: x => x.UploadedByUserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_MediaAssets_Flights_FlightId",
                        column: x => x.FlightId,
                        principalTable: "Flights",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "VideoFrames",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    MediaAssetId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    FrameIndex = table.Column<int>(type: "int", nullable: false),
                    TimestampMs = table.Column<long>(type: "bigint", nullable: false),
                    Sha256 = table.Column<byte[]>(type: "binary(32)", fixedLength: true, maxLength: 32, nullable: false),
                    SizeBytes = table.Column<long>(type: "bigint", nullable: false),
                    StorageKey = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VideoFrames", x => x.Id);
                    table.ForeignKey(
                        name: "FK_VideoFrames_MediaAssets_MediaAssetId",
                        column: x => x.MediaAssetId,
                        principalTable: "MediaAssets",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MediaAssets_FlightId_Sha256",
                table: "MediaAssets",
                columns: new[] { "FlightId", "Sha256" });

            migrationBuilder.CreateIndex(
                name: "IX_MediaAssets_Kind_ProcessingState",
                table: "MediaAssets",
                columns: new[] { "Kind", "ProcessingState" });

            migrationBuilder.CreateIndex(
                name: "IX_MediaAssets_StorageKey",
                table: "MediaAssets",
                column: "StorageKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MediaAssets_UploadedByUserId",
                table: "MediaAssets",
                column: "UploadedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_VideoFrames_MediaAssetId_FrameIndex",
                table: "VideoFrames",
                columns: new[] { "MediaAssetId", "FrameIndex" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_VideoFrames_StorageKey",
                table: "VideoFrames",
                column: "StorageKey",
                unique: true);

            // Hand-added (reviewed): accepted originals are immutable evidence (S07 §07.12, D04).
            // Processing columns may change; identity, bytes and provenance may not, and rows are never deleted.
            migrationBuilder.Sql(@"
CREATE TRIGGER dbo.TR_MediaAssets_ImmutableOriginal ON dbo.MediaAssets AFTER UPDATE AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS (SELECT 1 FROM inserted i JOIN deleted d ON i.Id = d.Id
               WHERE i.FlightId <> d.FlightId OR i.Kind <> d.Kind OR i.SizeBytes <> d.SizeBytes OR i.Sha256 <> d.Sha256
                  OR i.StorageKey <> d.StorageKey OR i.UploadedByUserId <> d.UploadedByUserId OR i.UploadedAtUtc <> d.UploadedAtUtc
                  OR i.ContentType <> d.ContentType OR i.EvidenceSource <> d.EvidenceSource)
        THROW 51005, 'Accepted media originals are immutable.', 1;
END");

            migrationBuilder.Sql(@"
CREATE TRIGGER dbo.TR_MediaAssets_NoDelete ON dbo.MediaAssets INSTEAD OF DELETE AS
BEGIN
    THROW 51006, 'Accepted media originals cannot be deleted.', 1;
END");

            migrationBuilder.Sql(@"
CREATE TRIGGER dbo.TR_VideoFrames_Immutable ON dbo.VideoFrames INSTEAD OF UPDATE, DELETE AS
BEGIN
    THROW 51007, 'Extracted frames are immutable.', 1;
END");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS dbo.TR_VideoFrames_Immutable;");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS dbo.TR_MediaAssets_NoDelete;");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS dbo.TR_MediaAssets_ImmutableOriginal;");

            migrationBuilder.DropTable(
                name: "VideoFrames");

            migrationBuilder.DropTable(
                name: "MediaAssets");
        }
    }
}
