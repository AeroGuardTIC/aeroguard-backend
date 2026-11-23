using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AeroGuard.DataAccess.Data.Migrations
{
    /// <inheritdoc />
    public partial class HumanReview : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "DetectionReviews",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    DetectionId = table.Column<long>(type: "bigint", nullable: false),
                    ReviewerUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    VersionNo = table.Column<int>(type: "int", nullable: false),
                    Verdict = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    Comment = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DetectionReviews", x => x.Id);
                    table.CheckConstraint("CK_DetectionReviews_VersionNo", "[VersionNo] >= 1");
                    table.ForeignKey(
                        name: "FK_DetectionReviews_AspNetUsers_ReviewerUserId",
                        column: x => x.ReviewerUserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_DetectionReviews_Detections_DetectionId",
                        column: x => x.DetectionId,
                        principalTable: "Detections",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ReviewDisputes",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DetectionId = table.Column<long>(type: "bigint", nullable: false),
                    OrganizationUnitId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    MissionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    FlightId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    State = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    EffectiveVerdict = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: true),
                    OpenedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReviewDisputes", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ReviewDisputes_Detections_DetectionId",
                        column: x => x.DetectionId,
                        principalTable: "Detections",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ReviewDisputes_Flights_FlightId",
                        column: x => x.FlightId,
                        principalTable: "Flights",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ReviewDisputes_Missions_MissionId",
                        column: x => x.MissionId,
                        principalTable: "Missions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ReviewDisputes_OrganizationUnits_OrganizationUnitId",
                        column: x => x.OrganizationUnitId,
                        principalTable: "OrganizationUnits",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ReviewDisputeEvents",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    DisputeId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Action = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    EffectiveVerdict = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: true),
                    Reason = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    ActorUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OccurredAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReviewDisputeEvents", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ReviewDisputeEvents_AspNetUsers_ActorUserId",
                        column: x => x.ActorUserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ReviewDisputeEvents_ReviewDisputes_DisputeId",
                        column: x => x.DisputeId,
                        principalTable: "ReviewDisputes",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DetectionReviews_DetectionId_ReviewerUserId_VersionNo",
                table: "DetectionReviews",
                columns: new[] { "DetectionId", "ReviewerUserId", "VersionNo" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DetectionReviews_ReviewerUserId",
                table: "DetectionReviews",
                column: "ReviewerUserId");

            migrationBuilder.CreateIndex(
                name: "IX_ReviewDisputeEvents_ActorUserId",
                table: "ReviewDisputeEvents",
                column: "ActorUserId");

            migrationBuilder.CreateIndex(
                name: "IX_ReviewDisputeEvents_DisputeId",
                table: "ReviewDisputeEvents",
                column: "DisputeId");

            migrationBuilder.CreateIndex(
                name: "IX_ReviewDisputes_DetectionId",
                table: "ReviewDisputes",
                column: "DetectionId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ReviewDisputes_FlightId",
                table: "ReviewDisputes",
                column: "FlightId");

            migrationBuilder.CreateIndex(
                name: "IX_ReviewDisputes_MissionId",
                table: "ReviewDisputes",
                column: "MissionId");

            migrationBuilder.CreateIndex(
                name: "IX_ReviewDisputes_OrganizationUnitId_State",
                table: "ReviewDisputes",
                columns: new[] { "OrganizationUnitId", "State" });

            // Hand-added (reviewed): human review evidence is append-only (D36/D37, S09 §09.6).
            migrationBuilder.Sql(@"
CREATE TRIGGER dbo.TR_DetectionReviews_AppendOnly ON dbo.DetectionReviews INSTEAD OF UPDATE, DELETE AS
BEGIN
    THROW 51020, 'Review versions are append-only.', 1;
END");

            migrationBuilder.Sql(@"
CREATE TRIGGER dbo.TR_ReviewDisputeEvents_AppendOnly ON dbo.ReviewDisputeEvents INSTEAD OF UPDATE, DELETE AS
BEGIN
    THROW 51021, 'Dispute history is append-only.', 1;
END");

            // The dispute row is the current projection: state may change, its target and custody may not.
            migrationBuilder.Sql(@"
CREATE TRIGGER dbo.TR_ReviewDisputes_NoDelete ON dbo.ReviewDisputes INSTEAD OF DELETE AS
BEGIN
    THROW 51022, 'Review disputes cannot be deleted.', 1;
END");

            migrationBuilder.Sql(@"
CREATE TRIGGER dbo.TR_ReviewDisputes_Guard ON dbo.ReviewDisputes AFTER UPDATE AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS (SELECT 1 FROM inserted i JOIN deleted d ON i.Id = d.Id
               WHERE i.DetectionId <> d.DetectionId OR i.OrganizationUnitId <> d.OrganizationUnitId
                  OR i.MissionId <> d.MissionId OR i.FlightId <> d.FlightId OR i.OpenedAtUtc <> d.OpenedAtUtc)
        THROW 51023, 'Dispute target and custody are immutable.', 1;
END");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS dbo.TR_ReviewDisputes_Guard;");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS dbo.TR_ReviewDisputes_NoDelete;");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS dbo.TR_ReviewDisputeEvents_AppendOnly;");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS dbo.TR_DetectionReviews_AppendOnly;");

            migrationBuilder.DropTable(
                name: "DetectionReviews");

            migrationBuilder.DropTable(
                name: "ReviewDisputeEvents");

            migrationBuilder.DropTable(
                name: "ReviewDisputes");
        }
    }
}
