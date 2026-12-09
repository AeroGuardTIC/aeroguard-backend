using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AeroGuard.DataAccess.Data.Migrations
{
    /// <inheritdoc />
    public partial class MissedRiskRecords : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "MissedRiskRecords",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    RecordKey = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    VersionNo = table.Column<int>(type: "int", nullable: false),
                    AttemptId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ReviewerUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RiskClass = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    Comment = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false),
                    BoxXMin = table.Column<double>(type: "float", nullable: true),
                    BoxYMin = table.Column<double>(type: "float", nullable: true),
                    BoxXMax = table.Column<double>(type: "float", nullable: true),
                    BoxYMax = table.Column<double>(type: "float", nullable: true),
                    IsWithdrawn = table.Column<bool>(type: "bit", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MissedRiskRecords", x => x.Id);
                    table.CheckConstraint("CK_MissedRiskRecords_Box", "([BoxXMin] IS NULL AND [BoxYMin] IS NULL AND [BoxXMax] IS NULL AND [BoxYMax] IS NULL) OR ([BoxXMin] >= 0 AND [BoxYMin] >= 0 AND [BoxXMax] > [BoxXMin] AND [BoxYMax] > [BoxYMin])");
                    table.CheckConstraint("CK_MissedRiskRecords_Comment", "LEN([Comment]) >= 3");
                    table.CheckConstraint("CK_MissedRiskRecords_RiskClass", "[RiskClass] IS NULL OR [RiskClass] IN (N'Artificial Container', N'Breeding Place', N'Drain-Inlet', N'Tire', N'OTHER')");
                    table.CheckConstraint("CK_MissedRiskRecords_VersionNo", "[VersionNo] >= 1");
                    table.ForeignKey(
                        name: "FK_MissedRiskRecords_AnalysisAttempts_AttemptId",
                        column: x => x.AttemptId,
                        principalTable: "AnalysisAttempts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_MissedRiskRecords_AspNetUsers_ReviewerUserId",
                        column: x => x.ReviewerUserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MissedRiskRecords_AttemptId",
                table: "MissedRiskRecords",
                column: "AttemptId");

            migrationBuilder.CreateIndex(
                name: "IX_MissedRiskRecords_RecordKey_VersionNo",
                table: "MissedRiskRecords",
                columns: new[] { "RecordKey", "VersionNo" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MissedRiskRecords_ReviewerUserId",
                table: "MissedRiskRecords",
                column: "ReviewerUserId");

            // R4c records are human evidence: versions are appended, never edited or deleted (as SourceReviews).
            migrationBuilder.Sql(@"
CREATE TRIGGER dbo.TR_MissedRiskRecords_AppendOnly ON dbo.MissedRiskRecords INSTEAD OF UPDATE, DELETE AS
BEGIN
    THROW 51060, 'Missed-risk records are append-only.', 1;
END");
            // Every version of one record chain stays on the same AI run and with the same author.
            migrationBuilder.Sql(@"
CREATE TRIGGER dbo.TR_MissedRiskRecords_SameChain ON dbo.MissedRiskRecords AFTER INSERT AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS (SELECT 1 FROM inserted i JOIN dbo.MissedRiskRecords r ON r.RecordKey = i.RecordKey
               WHERE r.AttemptId <> i.AttemptId OR r.ReviewerUserId <> i.ReviewerUserId)
        THROW 51061, 'A missed-risk record keeps its AI run and its author in every version.', 1;
END");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Rolling back would delete human evidence: refuse once any record exists (restore a pre-#15 backup instead).
            migrationBuilder.Sql(@"
IF EXISTS (SELECT 1 FROM dbo.MissedRiskRecords)
    THROW 51062, 'MissedRiskRecords holds human evidence; restore the pre-migration backup instead of rolling back.', 1;");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS dbo.TR_MissedRiskRecords_SameChain;");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS dbo.TR_MissedRiskRecords_AppendOnly;");
            migrationBuilder.DropTable(
                name: "MissedRiskRecords");
        }
    }
}
