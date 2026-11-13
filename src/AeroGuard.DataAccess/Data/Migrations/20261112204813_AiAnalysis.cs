using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AeroGuard.DataAccess.Data.Migrations
{
    /// <inheritdoc />
    public partial class AiAnalysis : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AiJobs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OrganizationUnitId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    MissionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    FlightId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RequestedByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SelectionMode = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    ItemCount = table.Column<int>(type: "int", nullable: false),
                    State = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AiJobs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AiJobs_AspNetUsers_RequestedByUserId",
                        column: x => x.RequestedByUserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_AiJobs_Flights_FlightId",
                        column: x => x.FlightId,
                        principalTable: "Flights",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_AiJobs_Missions_MissionId",
                        column: x => x.MissionId,
                        principalTable: "Missions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_AiJobs_OrganizationUnits_OrganizationUnitId",
                        column: x => x.OrganizationUnitId,
                        principalTable: "OrganizationUnits",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "AiJobItems",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    JobId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Ordinal = table.Column<int>(type: "int", nullable: false),
                    MediaAssetId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    VideoFrameId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    SourceSha256 = table.Column<byte[]>(type: "binary(32)", fixedLength: true, maxLength: 32, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AiJobItems", x => x.Id);
                    table.CheckConstraint("CK_AiJobItems_OneSource", "([MediaAssetId] IS NOT NULL AND [VideoFrameId] IS NULL) OR ([MediaAssetId] IS NULL AND [VideoFrameId] IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_AiJobItems_AiJobs_JobId",
                        column: x => x.JobId,
                        principalTable: "AiJobs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_AiJobItems_MediaAssets_MediaAssetId",
                        column: x => x.MediaAssetId,
                        principalTable: "MediaAssets",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_AiJobItems_VideoFrames_VideoFrameId",
                        column: x => x.VideoFrameId,
                        principalTable: "VideoFrames",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "AnalysisAttempts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    JobId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    JobItemId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AttemptNumber = table.Column<int>(type: "int", nullable: false),
                    State = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    DeliveryCount = table.Column<int>(type: "int", nullable: false),
                    LeaseExpiresUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    RequestedByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    StartedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    FinishedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    Provenance = table.Column<string>(type: "nvarchar(10)", maxLength: 10, nullable: true),
                    EngineName = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    ModelName = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    ModelVersion = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    ImageWidth = table.Column<int>(type: "int", nullable: true),
                    ImageHeight = table.Column<int>(type: "int", nullable: true),
                    DetectionCount = table.Column<int>(type: "int", nullable: true),
                    FailureCode = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: true),
                    FailureDetail = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AnalysisAttempts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AnalysisAttempts_AiJobItems_JobItemId",
                        column: x => x.JobItemId,
                        principalTable: "AiJobItems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_AnalysisAttempts_AiJobs_JobId",
                        column: x => x.JobId,
                        principalTable: "AiJobs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_AnalysisAttempts_AspNetUsers_RequestedByUserId",
                        column: x => x.RequestedByUserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "Detections",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    AttemptId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    LocalIndex = table.Column<int>(type: "int", nullable: false),
                    ClassId = table.Column<int>(type: "int", nullable: false),
                    ClassName = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Confidence = table.Column<double>(type: "float", nullable: false),
                    XMin = table.Column<double>(type: "float", nullable: false),
                    YMin = table.Column<double>(type: "float", nullable: false),
                    XMax = table.Column<double>(type: "float", nullable: false),
                    YMax = table.Column<double>(type: "float", nullable: false),
                    Provenance = table.Column<string>(type: "nvarchar(10)", maxLength: 10, nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Detections", x => x.Id);
                    table.CheckConstraint("CK_Detections_Box", "[XMin] >= 0 AND [YMin] >= 0 AND [XMax] > [XMin] AND [YMax] > [YMin]");
                    table.CheckConstraint("CK_Detections_Confidence", "[Confidence] >= 0 AND [Confidence] <= 1");
                    table.ForeignKey(
                        name: "FK_Detections_AnalysisAttempts_AttemptId",
                        column: x => x.AttemptId,
                        principalTable: "AnalysisAttempts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AiJobItems_JobId_Ordinal",
                table: "AiJobItems",
                columns: new[] { "JobId", "Ordinal" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AiJobItems_MediaAssetId",
                table: "AiJobItems",
                column: "MediaAssetId");

            migrationBuilder.CreateIndex(
                name: "IX_AiJobItems_VideoFrameId",
                table: "AiJobItems",
                column: "VideoFrameId");

            migrationBuilder.CreateIndex(
                name: "IX_AiJobs_FlightId_CreatedAtUtc",
                table: "AiJobs",
                columns: new[] { "FlightId", "CreatedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_AiJobs_MissionId",
                table: "AiJobs",
                column: "MissionId");

            migrationBuilder.CreateIndex(
                name: "IX_AiJobs_OrganizationUnitId",
                table: "AiJobs",
                column: "OrganizationUnitId");

            migrationBuilder.CreateIndex(
                name: "IX_AiJobs_RequestedByUserId",
                table: "AiJobs",
                column: "RequestedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_AnalysisAttempts_JobId",
                table: "AnalysisAttempts",
                column: "JobId");

            migrationBuilder.CreateIndex(
                name: "IX_AnalysisAttempts_JobItemId_AttemptNumber",
                table: "AnalysisAttempts",
                columns: new[] { "JobItemId", "AttemptNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AnalysisAttempts_RequestedByUserId",
                table: "AnalysisAttempts",
                column: "RequestedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_AnalysisAttempts_State_LeaseExpiresUtc",
                table: "AnalysisAttempts",
                columns: new[] { "State", "LeaseExpiresUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_Detections_AttemptId_LocalIndex",
                table: "Detections",
                columns: new[] { "AttemptId", "LocalIndex" },
                unique: true);

            // Hand-added (reviewed): AI history is never rewritten or deleted (S08 §08.5 step 6, §08.13).
            migrationBuilder.Sql(@"
CREATE TRIGGER dbo.TR_AiJobs_Guard ON dbo.AiJobs AFTER UPDATE AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS (SELECT 1 FROM inserted i JOIN deleted d ON i.Id = d.Id
               WHERE i.OrganizationUnitId <> d.OrganizationUnitId OR i.MissionId <> d.MissionId OR i.FlightId <> d.FlightId
                  OR i.RequestedByUserId <> d.RequestedByUserId OR i.SelectionMode <> d.SelectionMode
                  OR i.ItemCount <> d.ItemCount OR i.CreatedAtUtc <> d.CreatedAtUtc)
        THROW 51008, 'AI job scope and selection are immutable.', 1;
END");

            migrationBuilder.Sql(@"
CREATE TRIGGER dbo.TR_AiJobs_NoDelete ON dbo.AiJobs INSTEAD OF DELETE AS
BEGIN
    THROW 51009, 'AI jobs cannot be deleted.', 1;
END");

            migrationBuilder.Sql(@"
CREATE TRIGGER dbo.TR_AiJobItems_Immutable ON dbo.AiJobItems INSTEAD OF UPDATE, DELETE AS
BEGIN
    THROW 51010, 'AI job selections are immutable.', 1;
END");

            // Queued/Processing attempts move forward; terminal attempts (Completed/Failed/Blocked) are frozen.
            migrationBuilder.Sql(@"
CREATE TRIGGER dbo.TR_AnalysisAttempts_Guard ON dbo.AnalysisAttempts AFTER UPDATE AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS (SELECT 1 FROM inserted i JOIN deleted d ON i.Id = d.Id
               WHERE d.State IN ('Completed', 'Failed', 'Blocked')
                  OR i.JobId <> d.JobId OR i.JobItemId <> d.JobItemId OR i.AttemptNumber <> d.AttemptNumber
                  OR i.RequestedByUserId <> d.RequestedByUserId OR i.CreatedAtUtc <> d.CreatedAtUtc
                  OR i.DeliveryCount < d.DeliveryCount)
        THROW 51011, 'Finished analysis attempts and attempt identity are immutable.', 1;
END");

            migrationBuilder.Sql(@"
CREATE TRIGGER dbo.TR_AnalysisAttempts_NoDelete ON dbo.AnalysisAttempts INSTEAD OF DELETE AS
BEGIN
    THROW 51012, 'Analysis attempts cannot be deleted.', 1;
END");

            migrationBuilder.Sql(@"
CREATE TRIGGER dbo.TR_Detections_AppendOnly ON dbo.Detections INSTEAD OF UPDATE, DELETE AS
BEGIN
    THROW 51013, 'Detections are append-only.', 1;
END");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS dbo.TR_Detections_AppendOnly;");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS dbo.TR_AnalysisAttempts_NoDelete;");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS dbo.TR_AnalysisAttempts_Guard;");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS dbo.TR_AiJobItems_Immutable;");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS dbo.TR_AiJobs_NoDelete;");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS dbo.TR_AiJobs_Guard;");

            migrationBuilder.DropTable(
                name: "Detections");

            migrationBuilder.DropTable(
                name: "AnalysisAttempts");

            migrationBuilder.DropTable(
                name: "AiJobItems");

            migrationBuilder.DropTable(
                name: "AiJobs");
        }
    }
}
